import { msg } from "../../../i18n/messages";
import { invertSelection, type EditorSelection, type SelectionMask } from "../../../image/selection";
import type { PluginContribution } from "../shell/contract";

/** 「选择」插件：全选 / 取消选择 / 反选。 */
export function useSelectPlugin(keys: {
  selection: EditorSelection | null;
  canvas: { w: number; h: number };
  selectAll: () => void;
  deselect: () => void;
  setSelectionMask: (mask: SelectionMask | null) => void;
}): PluginContribution {
  const { selection, canvas, selectAll, deselect, setSelectionMask } = keys;
  return {
    commands: [
      {
        id: "select.all",
        title: msg().layerEditor.plugins.select.all,
        shortcut: "Ctrl+A",
        menu: { id: "select", group: 1, order: 1 },
        run: selectAll,
      },
      {
        id: "select.deselect",
        title: msg().layerEditor.plugins.select.deselect,
        shortcut: "Ctrl+D",
        menu: { id: "select", group: 1, order: 2 },
        run: deselect,
      },
      {
        id: "select.invert",
        title: msg().layerEditor.plugins.select.invert,
        hint: msg().layerEditor.plugins.select.invertHint,
        menu: { id: "select", group: 1, order: 3 },
        enabled: selection !== null,
        run: () => {
          // 反选结果恒为掩码选区；原来是全选 = 反选后为空 = 清除选区
          const next = invertSelection(selection, canvas.w, canvas.h);
          setSelectionMask(next?.kind === "mask" ? next.mask : null);
        },
      },
    ],
  };
}
