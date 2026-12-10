import { PANEL_DOCK } from "../../../config/settings";
import type { PanelDef } from "./contract";

/**
 * 面板坞状态（纯函数 + 持久化，无 React）。
 * 所有返回新状态的函数都不修改入参。单列坞（右侧主坞）。
 */

/** 单列坞的持久化键与宽度参数（由 settings.json 的 panelDock 几何给出）。 */
const DOCK_CONFIG = {
  storageKey: "sprite-pipeline.le-dock.v1",
  defaultWidthPx: PANEL_DOCK.defaultWidthPx,
  minWidthPx: PANEL_DOCK.minWidthPx,
  maxWidthPx: PANEL_DOCK.maxWidthPx,
} as const;

export interface DockState {
  /** 坞宽（px） */
  width: number;
  /** 整个坞收成窄条 */
  hidden: boolean;
  /** 用户动过折叠状态的面板：id → 是否折叠。没动过的面板不在里面（以 defaultCollapsed 为准）。 */
  collapsed: Record<string, boolean>;
}

export function defaultDockState(): DockState {
  return { width: DOCK_CONFIG.defaultWidthPx, hidden: false, collapsed: {} };
}

/** 夹进 [min, max] 并取整；NaN 回退默认宽。 */
export function clampDockWidth(w: number): number {
  if (Number.isNaN(w)) return DOCK_CONFIG.defaultWidthPx;
  return Math.round(Math.min(DOCK_CONFIG.maxWidthPx, Math.max(DOCK_CONFIG.minWidthPx, w)));
}

function isRecord(v: unknown): v is Record<string, unknown> {
  return typeof v === "object" && v !== null && !Array.isArray(v);
}

/**
 * 读持久化状态。取不到存储、抛错、非 JSON、形状不对 → 默认状态。
 * 合法时：width 过 clampDockWidth；hidden 只认 true；collapsed 只保留布尔值的键。
 */
export function loadDockState(storage?: Pick<Storage, "getItem">): DockState {
  try {
    const raw = (storage ?? globalThis.localStorage).getItem(DOCK_CONFIG.storageKey);
    if (raw === null) return defaultDockState();
    const parsed: unknown = JSON.parse(raw);
    if (!isRecord(parsed) || typeof parsed.width !== "number" || !isRecord(parsed.collapsed)) {
      return defaultDockState();
    }
    const collapsed: Record<string, boolean> = {};
    for (const [id, value] of Object.entries(parsed.collapsed)) {
      if (typeof value === "boolean") collapsed[id] = value;
    }
    return { width: clampDockWidth(parsed.width), hidden: parsed.hidden === true, collapsed };
  } catch {
    return defaultDockState();
  }
}

/** 写持久化状态；写失败静默。 */
export function saveDockState(state: DockState, storage?: Pick<Storage, "setItem">): void {
  try {
    (storage ?? globalThis.localStorage).setItem(DOCK_CONFIG.storageKey, JSON.stringify(state));
  } catch {
    /* 写失败静默：面板坞退化为会话内状态 */
  }
}

/** 面板当前是否折叠：用户动过则以用户为准，否则取 defaultCollapsed。 */
export function isPanelCollapsed(state: DockState, panel: Pick<PanelDef, "id" | "defaultCollapsed">): boolean {
  if (Object.prototype.hasOwnProperty.call(state.collapsed, panel.id)) {
    return state.collapsed[panel.id];
  }
  return panel.defaultCollapsed === true;
}

/** 翻转一个面板的折叠状态。 */
export function togglePanel(state: DockState, panel: Pick<PanelDef, "id" | "defaultCollapsed">): DockState {
  const next = !isPanelCollapsed(state, panel);
  return { ...state, collapsed: { ...state.collapsed, [panel.id]: next } };
}

/** 翻转整坞收起。 */
export function toggleDockHidden(state: DockState): DockState {
  return { ...state, hidden: !state.hidden };
}

/** 拖的是坞的左边缘：指针向左移动（dx 为负）= 变宽。 */
export function resizeDock(state: DockState, startWidth: number, dx: number): DockState {
  return { ...state, width: clampDockWidth(startWidth - dx) };
}
