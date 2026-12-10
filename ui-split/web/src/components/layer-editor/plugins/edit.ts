import { msg } from "../../../i18n/messages";
import type { PluginContribution } from "../shell/contract";

/**
 * 「编辑」插件：撤销 / 重做 / 剪贴板 / 清除 / 翻转。
 */
export function useEditPlugin(keys: {
  canUndo: boolean;
  canRedo: boolean;
  undo: () => void;
  redo: () => void;
  /** 下一步撤销 / 重做的动作名（菜单标签后缀，无则只显示「撤销 / 重做」） */
  undoLabel?: string;
  redoLabel?: string;
  copy: () => void;
  cut: () => void;
  paste: () => Promise<void>;
  /** 保存中或 AI 任务进行中：粘贴与面板「＋粘贴」同口径置灰 */
  busy: boolean;
  /** 清除选区像素（失败原因进提示条） */
  clear: () => void;
  flipLayer: (axis: "h" | "v") => void;
}): PluginContribution {
  const {
    canUndo,
    canRedo,
    undo,
    redo,
    undoLabel,
    redoLabel,
    copy,
    cut,
    paste,
    busy,
    clear,
    flipLayer,
  } = keys;
  const t = msg().layerEditor.plugins.edit;
  return {
    commands: [
      {
        id: "edit.undo",
        title: undoLabel ? `${t.undo}：${undoLabel}` : t.undo,
        shortcut: "Ctrl+Z",
        menu: { id: "edit", group: 1, order: 1 },
        enabled: canUndo,
        run: undo,
      },
      {
        id: "edit.redo",
        title: redoLabel ? `${t.redo}：${redoLabel}` : t.redo,
        shortcut: ["Ctrl+Y", "Ctrl+Shift+Z"],
        menu: { id: "edit", group: 1, order: 2 },
        enabled: canRedo,
        run: redo,
      },
      {
        id: "edit.cut",
        title: t.cut,
        hint: t.cutHint,
        shortcut: "Ctrl+X",
        menu: { id: "edit", group: 2, order: 1 },
        run: cut,
      },
      {
        id: "edit.copy",
        title: t.copy,
        hint: t.copyHint,
        shortcut: "Ctrl+C",
        menu: { id: "edit", group: 2, order: 2 },
        run: copy,
      },
      {
        id: "edit.paste",
        title: t.paste,
        hint: t.pasteHint,
        shortcut: "Ctrl+V",
        menu: { id: "edit", group: 2, order: 3 },
        enabled: !busy,
        run: () => void paste(),
      },
      {
        id: "edit.clear",
        title: t.clear,
        hint: t.clearHint,
        shortcut: ["Delete", "Backspace"],
        menu: { id: "edit", group: 2, order: 4 },
        run: clear,
      },
      {
        id: "edit.flipH",
        title: t.flipH,
        hint: t.flipHHint,
        menu: { id: "edit", group: 3, order: 1, submenu: msg().layerEditor.tools.move },
        run: () => flipLayer("h"),
      },
      {
        id: "edit.flipV",
        title: t.flipV,
        hint: t.flipVHint,
        menu: { id: "edit", group: 3, order: 2, submenu: msg().layerEditor.tools.move },
        run: () => flipLayer("v"),
      },
    ],
  };
}
