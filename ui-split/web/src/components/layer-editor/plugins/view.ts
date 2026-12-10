import { fmt, msg } from "../../../i18n/messages";
import type { CommandDef, PluginContribution } from "../shell/contract";

/**
 * 「视图」插件：适合窗口 / 原始大小 / 缩放档位 / 标尺 / 参考线 / 网格吸附 / 平铺预览 / 蒙版覆盖层。
 *
 * 状态开关一律是勾选型命令（checked = 当前状态），菜单和快捷键共用同一个切换函数。
 */
export function useViewPlugin(keys: {
  /** 缩放档位清单（比例，1 = 100%） */
  zoomSteps: readonly number[];
  zoom: number;
  fitWindow: () => void;
  setZoom: (zoom: number) => void;
  rulerVisible: boolean;
  setRulerVisible: (on: boolean) => void;
  guidesVisible: boolean;
  setGuidesVisible: (on: boolean) => void;
  hasGuides: boolean;
  clearGuides: () => void;
  gridEnabled: boolean;
  setGridEnabled: (on: boolean) => void;
  tileMode: boolean;
  setTileMode: (on: boolean) => void;
  /** 蒙版红宝石覆盖层只在蒙版编辑态里有意义 */
  isMaskEditing: boolean;
  maskOverlay: boolean;
  setMaskOverlay: (on: boolean) => void;
}): PluginContribution {
  const {
    zoomSteps,
    zoom,
    fitWindow,
    setZoom,
    rulerVisible,
    setRulerVisible,
    guidesVisible,
    setGuidesVisible,
    hasGuides,
    clearGuides,
    gridEnabled,
    setGridEnabled,
    tileMode,
    setTileMode,
    isMaskEditing,
    maskOverlay,
    setMaskOverlay,
  } = keys;
  const t = msg().layerEditor.plugins.view;
  const zoomCommands = zoomSteps.map(
    (z, i): CommandDef => ({
      id: `view.zoom.${z}`,
      title: `${Math.round(z * 100)}%`,
      hint: fmt(t.zoomTo, { pct: Math.round(z * 100) }),
      menu: { id: "view", group: 1, order: 3 + i, submenu: t.zoomSub },
      checked: Math.abs(zoom - z) < 0.001,
      run: () => setZoom(z),
    })
  );
  return {
    commands: [
      {
        id: "view.fit",
        title: t.fit,
        hint: t.fitHint,
        menu: { id: "view", group: 1, order: 1 },
        run: fitWindow,
      },
      {
        id: "view.actualSize",
        title: t.actualSize,
        hint: t.actualSizeHint,
        menu: { id: "view", group: 1, order: 2 },
        run: () => setZoom(1),
      },
      ...zoomCommands,
      {
        id: "view.ruler",
        title: t.ruler,
        hint: t.rulerHint,
        shortcut: "Ctrl+R",
        menu: { id: "view", group: 2, order: 1 },
        checked: rulerVisible,
        run: () => setRulerVisible(!rulerVisible),
      },
      {
        id: "view.guides",
        title: t.guides,
        hint: t.guidesHint,
        shortcut: "Ctrl+Semicolon",
        menu: { id: "view", group: 2, order: 2 },
        checked: guidesVisible,
        run: () => setGuidesVisible(!guidesVisible),
      },
      {
        id: "view.clearGuides",
        title: t.clearGuides,
        hint: t.clearGuidesHint,
        menu: { id: "view", group: 2, order: 3 },
        enabled: hasGuides,
        run: clearGuides,
      },
      {
        id: "view.gridSnap",
        title: t.gridSnap,
        shortcut: "Ctrl+Quote",
        menu: { id: "view", group: 2, order: 4 },
        checked: gridEnabled,
        run: () => setGridEnabled(!gridEnabled),
      },
      {
        id: "view.tile",
        title: t.tile,
        hint: t.tileHint,
        menu: { id: "view", group: 2, order: 5 },
        checked: tileMode,
        run: () => setTileMode(!tileMode),
      },
      {
        id: "view.maskOverlay",
        title: t.maskOverlay,
        hint: t.maskOverlayHint,
        shortcut: ["\\", "Shift+|"],
        menu: { id: "view", group: 3, order: 1 },
        enabled: isMaskEditing,
        checked: maskOverlay,
        run: () => setMaskOverlay(!maskOverlay),
      },
    ],
  };
}
