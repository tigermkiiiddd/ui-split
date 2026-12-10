/**
 * 画布叠加框的显隐（图层面板「叠加层」组里的两个开关）：各自独立，像图层的眼睛一样。
 * 只影响画布显示，不进后端、不进撤销栈。默认显示；记住的选择按 kind 存 localStorage。
 */
export type OverlayKind = "moss" | "split";

export interface OverlayToggle {
  visible: boolean;
  onToggle: () => void;
}

const STORAGE_KEY: Record<OverlayKind, string> = {
  moss: "ui-split.overlay.moss",
  split: "ui-split.overlay.split",
};

export function readOverlayVisible(kind: OverlayKind): boolean {
  try {
    return localStorage.getItem(STORAGE_KEY[kind]) !== "0";
  } catch {
    return true; // 存储不可用（隐私模式等）：退回默认显示
  }
}

export function writeOverlayVisible(kind: OverlayKind, visible: boolean): void {
  try {
    localStorage.setItem(STORAGE_KEY[kind], visible ? "1" : "0");
  } catch {
    // 记不住就只是本次会话内生效
  }
}
