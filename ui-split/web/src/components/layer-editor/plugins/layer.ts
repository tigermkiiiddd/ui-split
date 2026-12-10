import { createElement } from "react";
import { msg } from "../../../i18n/messages";
import { lockedRefusal, maskApplies, maskRefusal, type EditorLayer } from "../../../image/layerDoc";
import { LayersPanel, type LayersPanelProps } from "../panels/LayersPanel";
import { PropertiesPanel } from "../panels/PropertiesPanel";
import type { PluginContribution } from "../shell/contract";

/**
 * 「图层」插件：新建 / 复制 / 删除 / 合并 / 排列 / 显隐 / 锁定 / 蒙版 / 曲线 / 栅格化，
 * 以及登记「属性」「图层」两块面板。
 *
 * 作用对象都是**选中层**：没有选中层时依赖它的命令置灰；只对某一种层有意义的命令（编辑曲线、
 * 栅格化）不适用时直接隐藏，不占菜单位置。面板里的按钮都是这些命令的入口，不另写逻辑。
 */
export function useLayerPlugin(keys: {
  /** 选中层；没有 = undefined */
  layer: EditorLayer | undefined;
  /** 正在编辑蒙版的层 id */
  maskEditId: string | null;
  /** 保存中或 AI 任务进行中：新建 / 合并与图层面板同口径置灰 */
  busy: boolean;
  canMergeDown: boolean;
  addBlankLayer: () => void;
  addCurveLayer: () => void;
  duplicate: (id: string) => void;
  remove: (id: string) => void;
  mergeDown: () => void;
  moveOrder: (id: string, dir: number) => void;
  toggleVisible: (id: string) => void;
  toggleLock: (id: string) => void;
  addMask: (id: string) => void;
  removeMask: (id: string) => void;
  /** 蒙版显影开关取反（停用 ↔ 启用；蒙版数据不动） */
  toggleMaskEnabled: (id: string) => void;
  /** 进入/退出某层的蒙版编辑态（null = 退出） */
  setMaskEdit: (id: string | null) => void;
  editCurve: (id: string) => void;
  rasterizeSmartLayer: (id: string) => void;
  /** 文字图层（H 包）：属性面板「文字」组的数据与改参入口（选中文字层时渲染）。 */
  textProps?: {
    fonts: string[] | null;
    onPatch: (layerId: string, patch: Partial<import("../../../image/layerDoc").TextParams>) => void;
  };
  /** 栅格化文字（H 包）：文字层 → 普通像素层（保留渲染位图，丢属性）。 */
  rasterizeTextLayer: (id: string) => void;
  /** 图层面板要读的文档与编辑入口（命令之外的那部分：缓冲、选中、改名、不透明度、手势写入口） */
  panelData: Omit<LayersPanelProps, "commands" | "maskEditId" | "onSetMaskEdit">;
}): PluginContribution {
  const {
    layer,
    maskEditId,
    busy,
    canMergeDown,
    addBlankLayer,
    addCurveLayer,
    duplicate,
    remove,
    mergeDown,
    moveOrder,
    toggleVisible,
    toggleLock,
    addMask,
    removeMask,
    toggleMaskEnabled,
    setMaskEdit,
    editCurve,
    rasterizeSmartLayer,
    textProps,
    rasterizeTextLayer,
    panelData,
  } = keys;
  const hasLayer = layer !== undefined;
  const isCurve = (layer?.kind ?? "pixel") === "curve";
  const t = msg().layerEditor.plugins.layer;
  /** 锁定层不许删、不许作为上层合并走（准入单源 lockedRefusal）；拒绝文案即置灰原因 */
  const deleteRefusal = layer ? lockedRefusal(layer, "delete") : null;
  const mergeRefusal = layer ? lockedRefusal(layer, "merge") : null;
  /** 能不能挂蒙版（准入单源 maskRefusal）；拒绝文案即置灰原因 */
  const maskAddRefusal = layer ? maskRefusal(layer) : null;
  /** 对选中层执行；没有选中层时命令本就置灰，这里只是让类型收窄 */
  const onSelected = (act: (id: string) => void) => () => {
    if (layer) act(layer.id);
  };
  return {
    commands: [
      {
        id: "layer.newBlank",
        title: t.newBlank,
        hint: t.newBlankHint,
        menu: { id: "layer", group: 1, order: 1 },
        enabled: !busy,
        run: addBlankLayer,
      },
      {
        id: "layer.newCurve",
        title: t.newCurve,
        hint: t.newCurveHint,
        menu: { id: "layer", group: 1, order: 2 },
        enabled: !busy,
        run: addCurveLayer,
      },
      {
        id: "layer.duplicate",
        title: t.duplicate,
        menu: { id: "layer", group: 2, order: 1 },
        enabled: hasLayer,
        run: onSelected(duplicate),
      },
      {
        id: "layer.delete",
        title: t.delete,
        hint: deleteRefusal ?? t.deleteHint,
        menu: { id: "layer", group: 2, order: 2 },
        enabled: hasLayer && !deleteRefusal,
        run: onSelected(remove),
      },
      {
        id: "layer.mergeDown",
        title: t.mergeDown,
        hint: mergeRefusal ?? (canMergeDown ? t.mergeDownHint : t.mergeNoBelow),
        menu: { id: "layer", group: 2, order: 3 },
        enabled: !busy && canMergeDown && !mergeRefusal,
        run: mergeDown,
      },
      {
        id: "layer.moveUp",
        title: t.moveUp,
        hint: t.moveUpHint,
        menu: { id: "layer", group: 3, order: 1, submenu: t.arrangeSub },
        enabled: hasLayer,
        run: onSelected((id) => moveOrder(id, 1)),
      },
      {
        id: "layer.moveDown",
        title: t.moveDown,
        hint: t.moveDownHint,
        menu: { id: "layer", group: 3, order: 2, submenu: t.arrangeSub },
        enabled: hasLayer,
        run: onSelected((id) => moveOrder(id, -1)),
      },
      {
        id: "layer.visible",
        title: t.visible,
        hint: t.visibleHint,
        menu: { id: "layer", group: 4, order: 1 },
        enabled: hasLayer,
        checked: layer?.visible === true,
        run: onSelected(toggleVisible),
      },
      {
        id: "layer.lock",
        title: t.lock,
        hint: t.lockHint,
        menu: { id: "layer", group: 4, order: 2 },
        enabled: hasLayer,
        checked: layer?.locked === true,
        run: onSelected(toggleLock),
      },
      {
        id: "layer.mask.add",
        title: t.maskAdd,
        hint: maskAddRefusal ?? t.maskAddHint,
        menu: { id: "layer", group: 5, order: 1, submenu: t.maskSub },
        enabled: hasLayer && !maskAddRefusal && layer?.hasMask !== true,
        run: onSelected(addMask),
      },
      {
        id: "layer.mask.edit",
        title: t.maskEdit,
        hint: t.maskEditHint,
        menu: { id: "layer", group: 5, order: 2, submenu: t.maskSub },
        enabled: layer?.hasMask === true && !isCurve,
        checked: layer !== undefined && maskEditId === layer.id,
        run: onSelected((id) => setMaskEdit(maskEditId === id ? null : id)),
      },
      {
        id: "layer.mask.enabled",
        title: t.maskEnabled,
        hint: t.maskEnabledHint,
        menu: { id: "layer", group: 5, order: 3, submenu: t.maskSub },
        enabled: layer?.hasMask === true,
        checked: layer !== undefined && maskApplies(layer),
        run: onSelected(toggleMaskEnabled),
      },
      {
        id: "layer.mask.remove",
        title: t.maskRemove,
        hint: t.maskRemoveHint,
        menu: { id: "layer", group: 5, order: 4, submenu: t.maskSub },
        enabled: layer?.hasMask === true,
        run: onSelected(removeMask),
      },
      {
        id: "layer.editCurve",
        title: t.editCurve,
        hint: t.editCurveHint,
        menu: { id: "layer", group: 6, order: 1 },
        hidden: !isCurve || !hasLayer,
        run: onSelected(editCurve),
      },
      {
        id: "layer.rasterize",
        title: t.rasterize,
        hint: t.rasterizeHint,
        menu: { id: "layer", group: 6, order: 2 },
        hidden: layer?.kind !== "smart",
        run: onSelected(rasterizeSmartLayer),
      },
      {
        id: "layer.rasterizeText",
        title: t.rasterizeText,
        hint: t.rasterizeTextHint,
        menu: { id: "layer", group: 6, order: 3 },
        hidden: layer?.kind !== "text",
        run: onSelected(rasterizeTextLayer),
      },
    ],
    panels: [
      {
        id: "properties",
        title: t.propertiesPanel,
        order: 10,
        render: ({ commands }) =>
          createElement(PropertiesPanel, { layer, commands, text: textProps }),
      },
      {
        id: "layers",
        title: t.layersPanel,
        order: 40,
        grow: true,
        render: ({ commands }) =>
          createElement(LayersPanel, { ...panelData, maskEditId, onSetMaskEdit: setMaskEdit, commands }),
      },
    ],
  };
}
