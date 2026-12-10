/**
 * IndexedDB 本地持久化（ui-split 前端）：增量快照（图层文档 + 图片资产 + 版面/元数据 + 会话）。
 *
 * 定位（2026-11-29 定稿）：**IndexedDB 是用户数据的真身（兜底），后端是工作缓存**。
 * 后端每次重新部署都会清空（容器重建），且会回收离线超过 10 分钟的访客图片字节；前端从这里的增量快照
 * 按 check → 上传缺件 → commit 增量恢复回后端（见 `storage/localBackup.ts`）。这里只做最小接口。
 *
 * 增量口径：每次变动只写**小而变**的部分（文档 / 版面 / 元数据 / 会话），图片字节按资产引用只存一次、已有不再取。
 *
 * object store：
 * - `docs`：图层文档，键 = `${screenId}|${versionKey}`，索引 `screenId`；含 session（草稿会话态）与 hasChanges；
 * - `assets`：图片资产，键 = 资产引用串（draft-blob:<hash> 或 /api/gen?id=…，稳定不变），值是 Blob，索引 `screenId`；
 * - `screens`：界面元数据（名字 / 版面 layoutJson / 当前版本 versionKey + variantId / 宽高），键 = screenId；
 * - `screenSessions`：每界面一条 `{ screenId, ids, blob }`：`blob` 是后端 sessions.json 原文（不解析、原样存取），
 *   `ids` 是其中的会话号（增量恢复的缺件对照用，来自快照响应头 X-Session-Ids）。
 * - `agentSessions`（legacy）：v4 起的每会话一条存法，v6 起只剩待迁移的旧行（见 `readLegacyAgentSessions`），迁完即清空。
 *
 * v3：删除旧 `projects`（整份工程 zip 快照）store，本地不再存整包 zip。
 * v4：旧的按界面分桶 `sessions` store 迁入 `agentSessions`（见 `migrateLegacySessions`），随后删除旧 store。
 * v6：新增 `screenSessions`；旧 `agentSessions` 行由 `storage/localBackup.ts` 的一次性迁移转成界面 Blob（Worker 里剥离看图附图）。
 *
 * 约定：所有读写都经 `db()` 的单例连接；事务在同一个宏任务里建好就立刻发请求（中途不 await），
 * 否则浏览器会在 await 之间自动提交事务。中文注释，术语保留英文。
 */

import type { LayerDoc } from "../image/layerDoc";
import { clientLog } from "../api";

const DB_NAME = "sprite-pipeline.ui-split";
const DB_VERSION = 6;
const STORE_DOCS = "docs";
const STORE_ASSETS = "assets";
const STORE_SCREENS = "screens";
const STORE_AGENT_SESSIONS = "agentSessions";
const STORE_SCREEN_SESSIONS = "screenSessions";
const STORE_SESSIONS_LEGACY = "sessions";
const STORE_PROJECTS_LEGACY = "projects";

/** 界面元数据（版面 + 当前版本身份 + 名字 + 宽高）。无版本时 versionKey / variantId 为 null。 */
export interface LocalScreenMeta {
  screenId: string;
  name: string;
  /** 版面对象（即工程清单 manifest.layout 的形状；后端 screen.layoutJson 文本在快照时解析成对象）。 */
  layoutJson: unknown | null;
  /** 当前版本身份（= 工程的 versionKey）；无版本 = null。 */
  versionKey: string | null;
  /** 当前版本的代表图资产（= 版本 variantId）；无版本 = null。 */
  variantId: string | null;
  /** 版本创建时间（ISO，工程清单用）。 */
  versionCreatedAt: string | null;
  width: number;
  height: number;
  /** 最后写入时间（epoch ms）。 */
  updatedAt: number;
}

/** 一份本地图层文档记录（含草稿会话态）。 */
export interface LocalDocRecord {
  /** 复合键：screenId|versionKey（store 的 keyPath）。 */
  key: string;
  screenId: string;
  versionKey: string;
  doc: LayerDoc;
  /** 草稿与已保存版本是否有差异（工程清单 draftHasChanges）。 */
  hasChanges: boolean;
  /** 草稿会话态（参考线 / 参考图叠图），没有 = null。 */
  session: unknown | null;
  /** 该版本上的拆 UI 作业原文（后端 ui_split_jobs.json，逐条原样）。 */
  jobs: unknown[];
  /** 作业尝试引用的任务记录原文（后端任务表原样；尝试面板的提示词靠它）。老快照没有 = 缺省空。 */
  tasks?: unknown[];
  width: number;
  height: number;
  updatedAt: number;
}

/** 一条本地 agent 会话（展示轨；LLM 日志不经任何现有 GET 出口，见 localBackup.ts）。 */
export interface LocalAgentSession {
  sessionId: string;
  /** 会话当前所在界面。 */
  screenId: string;
  title: string;
  status: string;
  createdAt: number;
  updatedAt: number;
  /** 展示轨（messages）。 */
  messages: unknown[];
  /** 模型回放轨（LlmLog，保真原文）。 */
  llm: unknown[];
}

/** v3 旧 store `sessions` 的一条（按界面分桶，键 = screenId）。仅升级迁移用。 */
export interface LegacySessionsRecord {
  screenId: string;
  sessions: Omit<LocalAgentSession, "screenId">[];
  updatedAt: number;
}

/**
 * v3 → v4 迁移的纯决策：同一会话号若在多个界面的旧分桶里都有（会话被搬过界面），取所在界面快照时间最新的那份，
 * 即最后一次快照里它还在哪。每个会话号只出一条。
 */
export function migrateLegacySessions(legacy: LegacySessionsRecord[]): LocalAgentSession[] {
  const newest = new Map<string, { at: number; row: LocalAgentSession }>();
  for (const rec of legacy) {
    for (const s of rec.sessions) {
      const prev = newest.get(s.sessionId);
      if (!prev || rec.updatedAt > prev.at) {
        newest.set(s.sessionId, { at: rec.updatedAt, row: { ...s, screenId: rec.screenId } });
      }
    }
  }
  return [...newest.values()].map((v) => v.row);
}

/**
 * v4 → v5 迁移的纯决策：旧快照把后端版面文本（字符串）原样存进了 screens.layoutJson。
 * 字符串解析成对象（版面对象是唯一形状）；解析不了或解析出非对象的保留原样、记入 failed（不丢数据，也不静默改写）。
 */
export function migrateLayoutStrings(rows: Array<Record<string, unknown>>): {
  rows: Array<Record<string, unknown>>;
  failed: string[];
} {
  const failed: string[] = [];
  const out = rows.map((row) => {
    if (typeof row.layoutJson !== "string") return row;
    try {
      const parsed: unknown = JSON.parse(row.layoutJson);
      if (parsed !== null && typeof parsed === "object") return { ...row, layoutJson: parsed };
    } catch {
      // 解析失败：下面记入 failed，保留原串
    }
    failed.push(String(row.screenId));
    return row;
  });
  return { rows: out, failed };
}

/** 一份本地资产记录（Blob 原样存，不转 base64）。 */
interface LocalAssetRecord {
  /** 资产引用串（store 的 keyPath）。 */
  id: string;
  /** 归属界面（删除界面时按索引连带清理）。 */
  screenId: string;
  blob: Blob;
  updatedAt: number;
}

function docKeyOf(screenId: string, versionKey: string): string {
  return `${screenId}|${versionKey}`;
}

/** 打开（或首次创建）数据库。schema 变更只在这里做，调用方不感知。 */
export function openDb(): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    if (typeof indexedDB === "undefined") {
      reject(new Error("indexedDB is unavailable in this environment"));
      return;
    }
    const req = indexedDB.open(DB_NAME, DB_VERSION);
    req.onupgradeneeded = (ev: IDBVersionChangeEvent) => {
      const database = req.result;
      if (!database.objectStoreNames.contains(STORE_DOCS)) {
        const docs = database.createObjectStore(STORE_DOCS, { keyPath: "key" });
        docs.createIndex("screenId", "screenId", { unique: false });
      }
      if (!database.objectStoreNames.contains(STORE_ASSETS)) {
        const assets = database.createObjectStore(STORE_ASSETS, { keyPath: "id" });
        assets.createIndex("screenId", "screenId", { unique: false });
      }
      if (!database.objectStoreNames.contains(STORE_SCREENS)) {
        database.createObjectStore(STORE_SCREENS, { keyPath: "screenId" });
      }
      if (!database.objectStoreNames.contains(STORE_AGENT_SESSIONS)) {
        const agentSessions = database.createObjectStore(STORE_AGENT_SESSIONS, { keyPath: "sessionId" });
        agentSessions.createIndex("screenId", "screenId", { unique: false });
      }
      if (!database.objectStoreNames.contains(STORE_SCREEN_SESSIONS)) {
        database.createObjectStore(STORE_SCREEN_SESSIONS, { keyPath: "screenId" });
      }
      // v4：旧分桶 sessions 迁入 agentSessions（一次性），迁完删旧 store；迁移读在同一次升级事务里完成
      const upgradeTx = req.transaction;
      if (upgradeTx && database.objectStoreNames.contains(STORE_SESSIONS_LEGACY)) {
        const legacyReq = upgradeTx.objectStore(STORE_SESSIONS_LEGACY).getAll();
        legacyReq.onsuccess = () => {
          const target = upgradeTx.objectStore(STORE_AGENT_SESSIONS);
          for (const row of migrateLegacySessions(legacyReq.result as LegacySessionsRecord[])) target.put(row);
          database.deleteObjectStore(STORE_SESSIONS_LEGACY);
        };
      }
      // v5：界面版面由文本改为对象（一次性数据迁移，见 migrateLayoutStrings；迁移后恢复路径只见对象）
      if (upgradeTx && ev.oldVersion > 0 && ev.oldVersion < 5 && database.objectStoreNames.contains(STORE_SCREENS)) {
        const screensStore = upgradeTx.objectStore(STORE_SCREENS);
        const screensReq = screensStore.getAll();
        screensReq.onsuccess = () => {
          const before = screensReq.result as Array<Record<string, unknown>>;
          const { rows, failed } = migrateLayoutStrings(before);
          rows.forEach((row, i) => {
            if (row !== before[i]) screensStore.put(row);
          });
          if (failed.length > 0) {
            clientLog("app.localBackup", "screen layout migration kept string", { screenIds: failed }); // i18n-exempt
          }
        };
      }
      // v3：整份工程 zip 快照的旧 store 直接删（不做兼容迁移）
      if (database.objectStoreNames.contains(STORE_PROJECTS_LEGACY)) {
        database.deleteObjectStore(STORE_PROJECTS_LEGACY);
      }
    };
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error ?? new Error("indexedDB open failed"));
    req.onblocked = () => reject(new Error("indexedDB open blocked by another connection"));
  });
}

/** 单例连接：失败不缓存（下次调用重试）。 */
let dbPromise: Promise<IDBDatabase> | null = null;

function db(): Promise<IDBDatabase> {
  if (!dbPromise) {
    dbPromise = openDb().catch((err: unknown) => {
      dbPromise = null;
      throw err;
    });
  }
  return dbPromise;
}

/** 等事务落定：complete 才算成功，error / abort 一律拒绝（写失败不能被静默吞掉）。 */
function txDone(tx: IDBTransaction): Promise<void> {
  return new Promise((resolve, reject) => {
    tx.oncomplete = () => resolve();
    tx.onerror = () => reject(tx.error ?? new Error("indexedDB transaction failed"));
    tx.onabort = () => reject(tx.error ?? new Error("indexedDB transaction aborted"));
  });
}

/** 单个请求 → Promise。 */
function requestOf<T>(req: IDBRequest<T>): Promise<T> {
  return new Promise((resolve, reject) => {
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error ?? new Error("indexedDB request failed"));
  });
}

/**
 * 写一份图层文档（按 screenId + versionKey 覆盖）。session / hasChanges 不给时保留旧值
 * （编辑器只写文档，不应冲掉快照里的会话态）。
 */
export async function putDoc(
  screenId: string,
  versionKey: string,
  doc: LayerDoc,
  extra?: { session?: unknown | null; hasChanges?: boolean; jobs?: unknown[]; tasks?: unknown[] }
): Promise<void> {
  const key = docKeyOf(screenId, versionKey);
  const database = await db();
  const tx = database.transaction(STORE_DOCS, "readwrite");
  const store = tx.objectStore(STORE_DOCS);
  const existing = store.get(key);
  existing.onsuccess = () => {
    const prev = existing.result as LocalDocRecord | undefined;
    store.put({
      key,
      screenId,
      versionKey,
      doc,
      hasChanges: extra?.hasChanges ?? prev?.hasChanges ?? false,
      session: extra && "session" in extra ? (extra.session ?? null) : (prev?.session ?? null),
      jobs: extra?.jobs ?? prev?.jobs ?? [],
      tasks: extra?.tasks ?? prev?.tasks ?? [],
      width: doc.canvas.w,
      height: doc.canvas.h,
      updatedAt: Date.now(),
    } satisfies LocalDocRecord);
  };
  await txDone(tx);
}

/** 读一份图层文档；没有返回 null。 */
export async function getDoc(screenId: string, versionKey: string): Promise<LocalDocRecord | null> {
  const database = await db();
  const tx = database.transaction(STORE_DOCS, "readonly");
  const got = await requestOf<LocalDocRecord | undefined>(tx.objectStore(STORE_DOCS).get(docKeyOf(screenId, versionKey)));
  return got ?? null;
}

/** 写一份图片资产（Blob 原样存）；同 id 覆盖。 */
export async function putAsset(id: string, blob: Blob, screenId: string): Promise<void> {
  const database = await db();
  const tx = database.transaction(STORE_ASSETS, "readwrite");
  tx.objectStore(STORE_ASSETS).put({ id, screenId, blob, updatedAt: Date.now() } satisfies LocalAssetRecord);
  await txDone(tx);
}

/** 读一份图片资产；没有返回 null。 */
export async function getAsset(id: string): Promise<Blob | null> {
  const database = await db();
  const tx = database.transaction(STORE_ASSETS, "readonly");
  const got = await requestOf<LocalAssetRecord | undefined>(tx.objectStore(STORE_ASSETS).get(id));
  return got?.blob ?? null;
}

/** 写界面元数据：只覆盖给出的字段，其余保持旧值（名字 / 版面 / 版本身份各自独立更新）。 */
export async function putScreenMeta(
  meta: Partial<Omit<LocalScreenMeta, "updatedAt">> & { screenId: string }
): Promise<void> {
  const database = await db();
  const tx = database.transaction(STORE_SCREENS, "readwrite");
  const store = tx.objectStore(STORE_SCREENS);
  const existing = store.get(meta.screenId);
  existing.onsuccess = () => {
    const prev = existing.result as LocalScreenMeta | undefined;
    const merged: LocalScreenMeta = {
      screenId: meta.screenId,
      name: meta.name ?? prev?.name ?? "",
      layoutJson: "layoutJson" in meta ? (meta.layoutJson ?? null) : (prev?.layoutJson ?? null),
      versionKey: "versionKey" in meta ? (meta.versionKey ?? null) : (prev?.versionKey ?? null),
      variantId: "variantId" in meta ? (meta.variantId ?? null) : (prev?.variantId ?? null),
      versionCreatedAt: "versionCreatedAt" in meta ? (meta.versionCreatedAt ?? null) : (prev?.versionCreatedAt ?? null),
      width: meta.width ?? prev?.width ?? 0,
      height: meta.height ?? prev?.height ?? 0,
      updatedAt: Date.now(),
    };
    store.put(merged);
  };
  await txDone(tx);
}

/** 本地有哪些界面（按 updatedAt 新→旧）。 */
export async function listScreens(): Promise<LocalScreenMeta[]> {
  const database = await db();
  const tx = database.transaction(STORE_SCREENS, "readonly");
  const rows = await requestOf<LocalScreenMeta[]>(tx.objectStore(STORE_SCREENS).getAll());
  return rows.sort((a, b) => b.updatedAt - a.updatedAt);
}

/** 一界面的会话快照：sessions.json 原文（Blob，不解析）+ 会话号索引。 */
export interface LocalScreenSessions {
  screenId: string;
  ids: string[];
  blob: Blob;
}

/** 整份覆盖一界面的会话快照（快照与迁移共用同一写法）。 */
export async function putScreenSessions(screenId: string, ids: string[], blob: Blob): Promise<void> {
  const database = await db();
  const tx = database.transaction(STORE_SCREEN_SESSIONS, "readwrite");
  tx.objectStore(STORE_SCREEN_SESSIONS).put({ screenId, ids, blob } satisfies LocalScreenSessions);
  await txDone(tx);
}

/** 读一界面的会话快照；没有返回 null。 */
export async function getScreenSessions(screenId: string): Promise<LocalScreenSessions | null> {
  const database = await db();
  const tx = database.transaction(STORE_SCREEN_SESSIONS, "readonly");
  return (await requestOf<LocalScreenSessions | undefined>(tx.objectStore(STORE_SCREEN_SESSIONS).get(screenId))) ?? null;
}

/** 旧的每会话一条行（待迁移）。没有返回空数组。 */
export async function readLegacyAgentSessions(): Promise<LocalAgentSession[]> {
  const database = await db();
  const tx = database.transaction(STORE_AGENT_SESSIONS, "readonly");
  return requestOf<LocalAgentSession[]>(tx.objectStore(STORE_AGENT_SESSIONS).getAll());
}

/** 迁移完成后清空旧行。 */
export async function clearLegacyAgentSessions(): Promise<void> {
  const database = await db();
  const tx = database.transaction(STORE_AGENT_SESSIONS, "readwrite");
  tx.objectStore(STORE_AGENT_SESSIONS).clear();
  await txDone(tx);
}

/** 删一个界面的全部本地数据：文档、资产（按索引扫）、元数据、会话快照，以及未迁移的旧会话行（按索引扫）。 */
export async function deleteScreen(screenId: string): Promise<void> {
  const database = await db();
  const tx = database.transaction([STORE_DOCS, STORE_ASSETS, STORE_SCREENS, STORE_AGENT_SESSIONS, STORE_SCREEN_SESSIONS], "readwrite");
  for (const storeName of [STORE_DOCS, STORE_ASSETS, STORE_AGENT_SESSIONS]) {
    const req = tx.objectStore(storeName).index("screenId").openCursor(IDBKeyRange.only(screenId));
    req.onsuccess = () => {
      const cursor = req.result;
      if (!cursor) return;
      cursor.delete();
      cursor.continue();
    };
  }
  tx.objectStore(STORE_SCREENS).delete(screenId);
  tx.objectStore(STORE_SCREEN_SESSIONS).delete(screenId);
  await txDone(tx);
}
