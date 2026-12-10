import { useCallback, useEffect, useRef } from "react";
import { clientLog } from "../api";
import { snapshotScreen } from "../storage/localBackup";
import { useServerEvents } from "./useServerEvents";

/** 快照防抖（每界面）：连续编辑只在安静 1 秒后导出一次工程 zip。 */
const SNAPSHOT_DEBOUNCE_MS = 1000;

/**
 * 事件的快照目标。SSE 是全站广播（后端不按访客过滤），别人的界面、已删的界面 id 也会以事件到达；
 * 对它们快照只会换来 403/404。所以只认**后端当前清单里的界面**（ownIds，来自 GET /api/screens）；
 * 事件不带 screenId 的（reset）归当前界面。后台 run 落定的非当前界面仍会被快照（它在清单里）。
 */
export function snapshotTargetOf(ev: { screenId: string | null }, activeId: string | null, ownIds: readonly string[]): string | null {
  if (ev.screenId == null) return activeId;
  return ownIds.includes(ev.screenId) ? ev.screenId : null;
}

/**
 * 本地快照调度：界面切到它、或它的 drafts/screens 事件到达时，防抖后快照进 IndexedDB。
 * 快照是增量的（只写变动件，不整份覆盖），无需等回灌完成再快照。
 * 事件驱动，不轮询（AGENTS §3）。
 */
export function useLocalBackup(activeId: string | null, ownIds: readonly string[]): void {
  const timersRef = useRef(new Map<string, number>());
  /** 防抖期间有过会话事件的界面：下一次快照才重存会话 Blob（其余快照不碰 sessions.json）。 */
  const sessionsDirtyRef = useRef(new Set<string>());

  const snapshot = useCallback((screenId: string) => {
    const sessionsChanged = sessionsDirtyRef.current.delete(screenId);
    snapshotScreen(screenId, { sessionsChanged }).catch((err: unknown) => {
      const detail = String((err as { message?: unknown })?.message ?? err);
      clientLog("app.localBackup", "screen snapshot failed", { screenId, error: detail }); // i18n-exempt
    });
  }, []);

  const schedule = useCallback((screenId: string, sessionsChanged = false) => {
    if (sessionsChanged) sessionsDirtyRef.current.add(screenId);
    const prev = timersRef.current.get(screenId);
    if (prev !== undefined) window.clearTimeout(prev);
    const t = window.setTimeout(() => {
      timersRef.current.delete(screenId);
      snapshot(screenId);
    }, SNAPSHOT_DEBOUNCE_MS);
    timersRef.current.set(screenId, t);
  }, [snapshot]);

  // 页面隐藏/关闭前：待执行的防抖快照立即执行，不等防抖时间（否则关页窗口内的改动进不了 IndexedDB）
  useEffect(() => {
    const flush = () => {
      for (const [screenId, t] of timersRef.current) {
        window.clearTimeout(t);
        timersRef.current.delete(screenId);
        snapshot(screenId);
      }
    };
    const onVisibility = () => {
      if (document.visibilityState === "hidden") flush();
    };
    window.addEventListener("pagehide", flush);
    document.addEventListener("visibilitychange", onVisibility);
    return () => {
      window.removeEventListener("pagehide", flush);
      document.removeEventListener("visibilitychange", onVisibility);
    };
  }, [snapshot]);

  // 切到界面（回灌完成、可快照）时快照一次
  useEffect(() => {
    if (activeId) schedule(activeId);
  }, [activeId, schedule]);

  useServerEvents((ev) => {
    // agent 会话只在落定时快照（final/error/session），流式 token 不触发
    const agentSettled = ev.scope === "agent" && (ev.agentKind === "final" || ev.agentKind === "error" || ev.agentKind === "session");
    // uisplit = 拆 UI 作业变更（作业正文随文档快照，改了就要重存）
    if (ev.scope !== "drafts" && ev.scope !== "screens" && ev.scope !== "uisplit" && ev.scope !== "reset" && !agentSettled) return;
    const target = snapshotTargetOf(ev, activeId, ownIds);
    if (target) schedule(target, agentSettled);
  });

  // 卸载时取消未触发的快照（不再有人改这些界面）
  useEffect(() => {
    const timers = timersRef.current;
    return () => {
      for (const t of timers.values()) window.clearTimeout(t);
      timers.clear();
    };
  }, []);
}
