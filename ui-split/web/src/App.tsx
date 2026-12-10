import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import {
  ApiError,
  clientLog,
  createScreen,
  fetchScreens,
  importProjectFile,
  importScreenImage,
  loadDemoProject,
  type ScreenRow,
} from "./api";
import { useServerEvents } from "./hooks/useServerEvents";
import { useLocalBackup } from "./hooks/useLocalBackup";
import {
  localScreenMetas,
  refillScreenFromLocal,
  restoreScreenInBackground,
} from "./storage/localBackup";
import type { LocalScreenMeta } from "./storage/idb";
import { fmt, msg } from "./i18n/messages";
import { useMessages } from "./i18n/useMessages";
import { LanguageSwitch } from "./i18n/LanguageSwitch";
import { SettingsPanel } from "./components/SettingsPanel";
import { AgentConversationProvider } from "./components/agent/AgentConversationContext";
import { LayerEditor } from "./components/layer-editor/LayerEditor";
// 全局样式与设计 token（App 挂载点引入）
import "./app.css";

type ScreenSyncState = "synced" | "local" | "syncing" | "failed";

/** 同名界面区分用的短 id：去 `scr_` 前缀后取后 8 位（不足 8 位则原样）。 */
function shortScreenId(screenId: string): string {
  const bare = screenId.startsWith("scr_") ? screenId.slice(4) : screenId;
  return bare.length > 8 ? bare.slice(-8) : bare;
}

/**
 * UI Split 单页工作台（无路由）：主表面 = 图层编辑器本体（全屏 portal），**没有外层壳**。
 * - 界面选择器 / ＋界面 / 导入图片 / 导入工程 / 语言 都作为编辑器菜单栏右端的宿主入口（topbarExtras）；
 * - 设置入口在编辑器顶栏本体（LayerEditor 的 MenuBar right 区）。
 * 权威态在后端（§3/§11）：界面清单经 SSE 回源。本地备份（IndexedDB）是真身，后端是缓存：
 * - **启动按需同步、不自动全量恢复**：界面清单 = 后端清单 + 本地独有的界面（标「本地」）；编辑器立即挂载；
 * - 只有用户显式选中某个本地独有界面时，才对那 1 个界面调用 `restoreScreenInBackground` 恢复；
 * - 仅在恢复真正进行中标「同步中」，失败退出同步态标「同步失败」（切回可重试）；
 * - 本地独有界面在恢复完成前不挂编辑器数据（走占位），同步中时 agent 发送被拒并提示「这个界面还在同步，稍等」。
 */
export default function App() {
  const messages = useMessages();
  const m = messages.app;
  /** 后端界面清单（权威）。 */
  const [backendRows, setBackendRows] = useState<ScreenRow[]>([]);
  /** 本地有快照、后端还没有的界面。恢复成功后 refresh 把它移出这里。 */
  const [localOnly, setLocalOnly] = useState<LocalScreenMeta[]>([]);
  /** 此刻真正在跑 `restoreScreenInBackground` 的界面 id。 */
  const [syncingIds, setSyncingIds] = useState<ReadonlySet<string>>(() => new Set());
  /** 恢复失败的本地界面 id（切回该界面时清掉以重试）。 */
  const [failedSyncIds, setFailedSyncIds] = useState<ReadonlySet<string>>(() => new Set());
  const [activeId, setActiveId] = useState<string | null>(null);
  const [loadingDemo, setLoadingDemo] = useState(false);
  const [showSettings, setShowSettings] = useState(false);
  /** 自动建界面进行中（防 SSE 连发的 refresh 重复建）。 */
  const creatingRef = useRef(false);
  /** 界面清单拉过一次后为 true：之前的 refresh（SSE 等）不动清单。 */
  const bootedRef = useRef(false);
  /** 与 syncingIds 同步的同步锁，防同一渲染周期内重复触发。 */
  const syncingRef = useRef(new Set<string>());
  const [bootDone, setBootDone] = useState(false);

  const localOnlyIds = new Set(localOnly.map((p) => p.screenId));
  const activeIsLocalOnly = activeId !== null && localOnlyIds.has(activeId);
  const activeSyncing = activeId !== null && syncingIds.has(activeId);
  const screenOptions: Array<{ screenId: string; name: string; syncState: ScreenSyncState }> = [
    ...backendRows.map((r) => ({ screenId: r.screenId, name: r.name, syncState: "synced" as const })),
    ...localOnly.map((p) => ({
      screenId: p.screenId,
      name: p.name,
      syncState: (syncingIds.has(p.screenId)
        ? "syncing"
        : failedSyncIds.has(p.screenId)
          ? "failed"
          : "local") as ScreenSyncState,
    })),
  ];
  const nameCounts = new Map<string, number>();
  for (const s of screenOptions) {
    nameCounts.set(s.name, (nameCounts.get(s.name) ?? 0) + 1);
  }

  /**
   * 更新界面清单：
   * - 后端与本地都没有（新账号 / 空库）时自动建一个空界面；
   * - 自动选默认 `activeId` 时只在后端已有界面 `list` 里选 `list[0]`；若后端为空只有本地界面，保持 `null`（让用户主动选，避免刚登录自动触发同步）。
   */
  const applyList = useCallback(async (rows: ScreenRow[]): Promise<void> => {
    const locals = await localScreenMetas();
    const remote = new Set(rows.map((r) => r.screenId));
    const pending = locals.filter((p) => !remote.has(p.screenId));
    let list = rows;
    if (list.length === 0 && pending.length === 0) {
      if (creatingRef.current) return; // 建好后的 screens 事件会再刷一次
      creatingRef.current = true;
      try {
        const row = await createScreen(msg().app.newScreenDefaultName);
        clientLog("app.screens", "auto-created default screen", { screenId: row.screenId }); // i18n-exempt
        list = [row];
      } finally {
        creatingRef.current = false;
      }
    }
    setBackendRows(list);
    setLocalOnly(pending);
    setFailedSyncIds((prev) => {
      let changed = false;
      for (const id of prev) {
        if (remote.has(id)) changed = true;
      }
      if (!changed) return prev;
      const next = new Set(prev);
      for (const id of remote) next.delete(id);
      return next;
    });
    const allIds = new Set([...list.map((r) => r.screenId), ...pending.map((p) => p.screenId)]);
    setActiveId((cur) => (cur && allIds.has(cur) ? cur : (list[0]?.screenId ?? null)));
  }, []);

  const onListError = useCallback((err: unknown) => {
    if (err instanceof ApiError && err.status === 401) {
      setBackendRows([]);
      setLocalOnly([]);
      syncingRef.current.clear();
      setSyncingIds(new Set());
      setFailedSyncIds(new Set());
      setActiveId(null);
      return;
    }
    const detail = String((err as { message?: unknown })?.message ?? err);
    clientLog("app.screens", "screens load failed", { error: detail }); // i18n-exempt
  }, []);

  const refresh = useCallback((): Promise<void> => {
    if (!bootedRef.current) return Promise.resolve();
    return fetchScreens().then(applyList).catch(onListError);
  }, [applyList, onListError]);

  const onSelectScreen = useCallback((nextId: string | null) => {
    if (nextId !== null) {
      setFailedSyncIds((prev) => {
        if (!prev.has(nextId)) return prev;
        const next = new Set(prev);
        next.delete(nextId);
        return next;
      });
    }
    setActiveId(nextId);
  }, []);

  useServerEvents((ev) => {
    if (ev.scope === "screens" || ev.scope === "reset") refresh();
  });

  useEffect(() => {
    clientLog("app.lifecycle", "UI Split web 启动"); // i18n-exempt
    return () => clientLog("app.lifecycle", "UI Split web 卸载"); // i18n-exempt
  }, []);

  const onNewScreen = useCallback(() => {
    const name = window.prompt(msg().app.newScreenNamePrompt, msg().app.newScreenDefaultName)?.trim();
    if (!name) return;
    void createScreen(name)
      .then((row) => {
        clientLog("app.screens", "screen created", { screenId: row.screenId, name }); // i18n-exempt
        setActiveId(row.screenId);
        refresh();
      })
      .catch((err: unknown) => {
        const detail = String((err as { message?: unknown })?.message ?? err);
        clientLog("app.screens", "screen create failed", { error: detail, name }); // i18n-exempt
      });
  }, [refresh]);

  /** agent 新建了界面、对话已改挂过去：跟过去（同「+界面」的切换口径）。 */
  const onScreenMoved = useCallback(
    (screenId: string) => {
      clientLog("app.screens", "agent moved session to new screen", { screenId }); // i18n-exempt
      setActiveId(screenId);
      refresh();
    },
    [refresh]
  );

  /** 一次性提示条（§12 可追：同时进 clientLog）；4s 自动消失。 */
  const [notice, setNotice] = useState<string | null>(null);
  useEffect(() => {
    if (!notice) return;
    const t = window.setTimeout(() => setNotice(null), 4000);
    return () => window.clearTimeout(t);
  }, [notice]);

  /* ===== 本地备份（IndexedDB 是用户数据真身，后端是工作缓存）：按需单界面恢复 → 打开回灌 → 事件驱动快照 ===== */

  /** 回灌状态（每界面）：ok / failed；编辑器的会话与快照门控只看它。 */
  const [refill, setRefill] = useState<Record<string, "ok" | "failed">>({});
  /** 本页已恢复/回灌过的界面（不重复回灌）。 */
  const refillStartedRef = useRef(new Set<string>());

  // 1) 启动：仅拉轻量清单，不自动全量恢复本地备份
  useEffect(() => {
    void fetchScreens()
      .then(applyList)
      .then(() => {
        bootedRef.current = true;
        setBootDone(true);
      })
      .catch((err: unknown) => {
        bootedRef.current = true;
        setBootDone(true);
        onListError(err);
      });
  }, [applyList, onListError]);

  // 1b) 按需单界面同步：仅当用户显式选中了某个本地独有界面时，才对那 1 个界面调用恢复
  useEffect(() => {
    if (!bootDone || activeId === null || !localOnlyIds.has(activeId)) return;
    if (syncingRef.current.has(activeId) || failedSyncIds.has(activeId) || refillStartedRef.current.has(activeId)) return;
    const id = activeId;
    syncingRef.current.add(id);
    setSyncingIds((prev) => {
      if (prev.has(id)) return prev;
      const next = new Set(prev);
      next.add(id);
      return next;
    });
    void (async () => {
      try {
        const outcome = await restoreScreenInBackground(id);
        if (outcome.ok) {
          refillStartedRef.current.add(id); // 恢复时已带齐图片与会话，打开时不必再检查一遍
          setRefill((p) => ({ ...p, [id]: "ok" }));
          setFailedSyncIds((prev) => {
            if (!prev.has(id)) return prev;
            const next = new Set(prev);
            next.delete(id);
            return next;
          });
          await refresh(); // 等后端清单刷出它、移出 localOnly，再退出同步中态
        } else {
          setFailedSyncIds((prev) => {
            if (prev.has(id)) return prev;
            const next = new Set(prev);
            next.add(id);
            return next;
          });
          setNotice(fmt(msg().misc.image.projectFileImportFailed, { reason: outcome.reason }));
        }
      } catch (err: unknown) {
        const reason = String((err as { message?: unknown })?.message ?? err);
        setFailedSyncIds((prev) => {
          if (prev.has(id)) return prev;
          const next = new Set(prev);
          next.add(id);
          return next;
        });
        setNotice(fmt(msg().misc.image.projectFileImportFailed, { reason }));
      } finally {
        syncingRef.current.delete(id);
        setSyncingIds((prev) => {
          if (!prev.has(id)) return prev;
          const next = new Set(prev);
          next.delete(id);
          return next;
        });
      }
    })();
  }, [activeId, bootDone, localOnly, failedSyncIds, refresh]);

  // 2) 打开界面：每个页面会话回灌一次（补回后端回收的图片字节 + agent 会话）；本地独有界面不走回灌（由 1b 按需恢复）
  useEffect(() => {
    if (!bootDone || !activeId || activeIsLocalOnly || refillStartedRef.current.has(activeId)) return;
    const id = activeId;
    refillStartedRef.current.add(id);
    void refillScreenFromLocal(id)
      .then(() => setRefill((p) => ({ ...p, [id]: "ok" })))
      .catch((err: unknown) => {
        const detail = String((err as { message?: unknown })?.message ?? err);
        clientLog("app.localBackup", "screen refill failed", { screenId: id, error: detail }); // i18n-exempt
        setNotice(fmt(msg().misc.image.projectFileImportFailed, { reason: detail }));
        setRefill((p) => ({ ...p, [id]: "failed" }));
      });
  }, [activeId, bootDone, activeIsLocalOnly]);

  /**
   * 当前界面就绪 = 后端已有它（非本地独有且不在同步中）且本页回灌已完成。之后才允许任何按界面寻址的请求
   * （会话、快照）——本地未同步界面与占位 "default" 都不会被拿去请求。
   */
  const screenReady = activeId !== null && !activeIsLocalOnly && !activeSyncing && refill[activeId] !== undefined;

  // 3) 快照增量写入：只在界面就绪后，且只针对它（回灌未完成时快照会抢在回灌前 open 草稿）
  useLocalBackup(screenReady ? activeId : null, backendRows.map((r) => r.screenId));
  const sessionsEnabled = screenReady;

  /* ===== 加载内置演示项目：克隆一份全新可编辑工程 ===== */

  const onLoadDemo = useCallback(() => {
    if (loadingDemo) return;
    setLoadingDemo(true);
    void loadDemoProject()
      .then((res) => {
        clientLog("app.demo", "demo project loaded", { screenId: res.screenId }); // i18n-exempt
        setActiveId(res.screenId);
        refresh();
      })
      .catch((err: unknown) => {
        const detail = String((err as { message?: unknown })?.message ?? err);
        clientLog("app.demo", "demo project load failed", { error: detail }); // i18n-exempt
        setNotice(fmt(msg().layerEditor.canvasPicker.loadDemoFailed, { reason: detail }));
      })
      .finally(() => setLoadingDemo(false));
  }, [loadingDemo, refresh]);

  /* ===== 导入图片（功能①）：PNG/JPEG/WebP → POST /api/screen/import → 落源版本 ===== */

  const importInputRef = useRef<HTMLInputElement>(null);
  const [importing, setImporting] = useState(false);

  const onImportFileChosen = useCallback(
    (file: File) => {
      setImporting(true);
      void (async () => {
        try {
          // 没有选定界面就先用文件名（去扩展名）建一块，导入结果与名字都归它。
          let targetId = activeId;
          if (!targetId) {
            const baseName = file.name.replace(/\.[^.]+$/, "").trim() || msg().app.newScreenDefaultName;
            const row = await createScreen(baseName);
            targetId = row.screenId;
            setActiveId(targetId);
          }
          const bytes = await file.arrayBuffer();
          const res = await importScreenImage(targetId, file.name, bytes);
          clientLog("app.import", "screen image imported", { screenId: res.screenId, versionKey: res.versionKey, w: res.width, h: res.height }); // i18n-exempt
          setNotice(fmt(msg().app.importSuccess, { name: file.name, w: res.width, h: res.height }));
          refresh();
        } catch (err: unknown) {
          const detail = String((err as { message?: unknown })?.message ?? err);
          clientLog("app.import", "screen import failed", { error: detail, name: file.name }); // i18n-exempt
          setNotice(fmt(msg().app.importFailed, { reason: detail }));
        } finally {
          setImporting(false);
        }
      })();
    },
    [activeId, refresh]
  );

  /* ===== 导入工程文件（.uisp.zip）：后端恢复界面/版本/草稿/资产，前端切到该界面 ===== */

  const projectInputRef = useRef<HTMLInputElement>(null);
  const [importingProject, setImportingProject] = useState(false);

  const onProjectFileChosen = useCallback(
    (file: File) => {
      setImportingProject(true);
      void (async () => {
        try {
          const bytes = await file.arrayBuffer();
          const res = await importProjectFile(file.name, bytes);
          clientLog("app.projectFile", "project file imported", {
            screenId: res.screenId,
            versionKey: res.versionKey,
            assets: res.assetCount,
            screenCreated: res.screenCreated,
            versionCreated: res.versionCreated,
            hasChanges: res.draftHasChanges,
          }); // i18n-exempt
          setNotice(
            fmt(msg().misc.image.projectFileImported, {
              name: res.name,
              w: res.width,
              h: res.height,
              layers: res.draftHasChanges
                ? msg().layerEditor.plugins.file.importProjectHasChanges
                : msg().layerEditor.plugins.file.importProjectClean,
            })
          );
          setActiveId(res.screenId);
          refresh();
        } catch (err: unknown) {
          const detail = String((err as { message?: unknown })?.message ?? err);
          clientLog("app.projectFile", "project file import failed", { error: detail, name: file.name }); // i18n-exempt
          setNotice(fmt(msg().misc.image.projectFileImportFailed, { reason: detail }));
        } finally {
          setImportingProject(false);
        }
      })();
    },
    [refresh]
  );

  /**
   * 编辑器菜单栏右端的宿主入口（界面选择器 / ＋界面 / 导入图片 / 导入工程 / 语言）。
   * 壳层删掉后这些功能仍要在，只是位置从「外层顶栏」搬进编辑器顶栏——不新造第二套顶栏。
   */
  const topbarExtras: ReactNode = (
    <>
      <label className="le-head-screen">
        <span className="le-head-screen-label">{m.screenLabel}</span>
        <select
          value={activeId ?? ""}
          title={m.screenSwitchTitle}
          onChange={(e) => onSelectScreen(e.target.value || null)}
        >
          {activeId === null && screenOptions.length > 0 && (
            <option value="" disabled>
              {m.screenSwitchTitle}
            </option>
          )}
          {screenOptions.map((s) => {
            const baseLabel = (nameCounts.get(s.name) ?? 0) > 1 ? `${s.name} · ${shortScreenId(s.screenId)}` : s.name;
            const suffix =
              s.syncState === "syncing"
                ? m.syncingSuffix
                : s.syncState === "failed"
                  ? m.syncFailedSuffix
                  : s.syncState === "local"
                    ? m.localOnlySuffix
                    : "";
            return (
              <option key={s.screenId} value={s.screenId}>
                {`${baseLabel}${suffix}`}
              </option>
            );
          })}
        </select>
      </label>
      <button type="button" className="le-head-act" title={m.newScreenTitle} onClick={onNewScreen}>
        {m.newScreen}
      </button>
      {/* 功能①：导入（octet-stream + X-File-Name；无界面时先按文件名建界面） */}
      <input
        ref={importInputRef}
        type="file"
        accept="image/png,image/jpeg,image/webp"
        style={{ display: "none" }}
        onChange={(e) => {
          const file = e.target.files?.[0];
          e.target.value = "";
          if (file) onImportFileChosen(file);
        }}
      />
      <button
        type="button"
        className="le-head-act"
        title={m.importImageTitle}
        disabled={importing}
        onClick={() => importInputRef.current?.click()}
      >
        {m.importImage}
      </button>
      {/* 导入工程文件（.uisp.zip）：与「导入图片」是两个独立入口——这条恢复整个工程身份与全部资产 */}
      <input
        ref={projectInputRef}
        type="file"
        accept=".zip,application/zip"
        style={{ display: "none" }}
        onChange={(e) => {
          const file = e.target.files?.[0];
          e.target.value = "";
          if (file) onProjectFileChosen(file);
        }}
      />
      <button
        type="button"
        className="le-head-act"
        title={m.importProjectTitle}
        disabled={importingProject}
        onClick={() => projectInputRef.current?.click()}
      >
        {m.importProject}
      </button>
      <LanguageSwitch />
      {notice && (
        <span className="le-head-notice" role="alert">
          {notice}
        </span>
      )}
    </>
  );

  // 未同步的本地界面用占位 "default"（不发任何界面请求）。
  const editorScreenId = activeId !== null && !activeIsLocalOnly ? activeId : "default";

  return (
    <AgentConversationProvider
      screenId={activeIsLocalOnly ? null : activeId}
      onScreenMoved={onScreenMoved}
      enabled={sessionsEnabled}
      syncing={activeSyncing}
    >
      <LayerEditor
        key={editorScreenId}
        screenId={editorScreenId}
        loadingProject={loadingDemo || importingProject}
        onLoadDemo={onLoadDemo}
        onOpenSettings={() => setShowSettings(true)}
        topbarExtras={topbarExtras}
        syncing={activeSyncing}
      />
      {showSettings && <SettingsPanel onClose={() => setShowSettings(false)} />}
    </AgentConversationProvider>
  );
}
