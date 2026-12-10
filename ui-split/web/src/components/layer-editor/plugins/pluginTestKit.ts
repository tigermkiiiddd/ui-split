import { act, createElement } from "react";
import { createRoot } from "react-dom/client";
import { vi } from "vitest";
import { emptyDoc, type EditorLayer } from "../../../image/layerDoc";
import type { CanvasOverlayDef, CommandDef, PanelDef, PluginContribution } from "../shell/contract";
import type { useAiPlugin } from "./ai";
import type { useEditPlugin } from "./edit";
import type { useFilePlugin } from "./file";
import type { useImagePlugin } from "./image";
import type { useLayerPlugin } from "./layer";
import type { useSelectPlugin } from "./select";
import type { useViewPlugin } from "./view";

/**
 * 插件测试辅助：用一个只调用该 hook 的薄壳组件挂载，拿到它登记的命令；
 * 以及每个插件的「全默认入参」工厂（回调都是 vi.fn()），测试只覆盖关心的字段。
 */

export interface MountedPlugin<K> {
  /** 最近一次渲染登记的全部命令 */
  commands: () => CommandDef[];
  /** 最近一次渲染登记的全部面板 */
  panels: () => PanelDef[];
  /** 最近一次渲染登记的全部画布叠加层 */
  overlays: () => CanvasOverlayDef[];
  /** 按 id 取命令；取不到直接抛 */
  command: (id: string) => CommandDef;
  /** 换入参重渲染（登记内容每次渲染重算） */
  update: (keys: K) => void;
  unmount: () => void;
}

export function mountPlugin<K>(hook: (keys: K) => PluginContribution, keys: K): MountedPlugin<K> {
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
  let latest: CommandDef[] = [];
  let latestPanels: PanelDef[] = [];
  let latestOverlays: CanvasOverlayDef[] = [];
  function Harness({ keys: k }: { keys: K }) {
    const contribution = hook(k);
    latest = contribution.commands ?? [];
    latestPanels = contribution.panels ?? [];
    latestOverlays = contribution.overlays ?? [];
    return null;
  }
  const host = document.createElement("div");
  document.body.appendChild(host);
  const root = createRoot(host);
  act(() => root.render(createElement(Harness, { keys })));
  return {
    commands: () => latest,
    panels: () => latestPanels,
    overlays: () => latestOverlays,
    command: (id) => {
      const found = latest.find((c) => c.id === id);
      if (!found) throw new Error(`命令未登记：${id}`); // i18n-exempt: 测试辅助（只被测试引用），报错文本仅测试可见
      return found;
    },
    update: (next) => act(() => root.render(createElement(Harness, { keys: next }))),
    unmount: () => {
      act(() => root.unmount());
      host.remove();
    },
  };
}

/** 造一个选中层（只填必需字段）。 */
export function layerOf(over: Partial<EditorLayer> = {}): EditorLayer {
  return {
    id: "L1",
    name: "图层 1", // i18n-exempt: 测试夹具数据（只被测试引用）
    url: "",
    srcW: 8,
    srcH: 8,
    x: 0,
    y: 0,
    w: 8,
    h: 8,
    opacity: 1,
    visible: true,
    ...over,
  };
}

export type FileKeys = Parameters<typeof useFilePlugin>[0];
export type EditKeys = Parameters<typeof useEditPlugin>[0];
export type SelectKeys = Parameters<typeof useSelectPlugin>[0];
export type ImageKeys = Parameters<typeof useImagePlugin>[0];
export type LayerKeys = Parameters<typeof useLayerPlugin>[0];
export type ViewKeys = Parameters<typeof useViewPlugin>[0];
export type AiKeys = Parameters<typeof useAiPlugin>[0];

export function fileKeys(over: Partial<FileKeys> = {}): FileKeys {
  return {
    failedLayerCount: 0,
    smartLayerId: null,
    exportSmartLayer: vi.fn(),
    // 缺省按「没有界面身份、草稿没开」：导出两条命令仍在菜单里，但置灰（enabled=false）。
    // 要测可导出路径的用例显式传 hasScreen/hasDraft = true。
    exportProjectFile: vi.fn(),
    exportAssetPackage: vi.fn(),
    hasScreen: false,
    hasDraft: false,
    retryFailedLayers: vi.fn(),
    ...over,
  };
}

export function editKeys(over: Partial<EditKeys> = {}): EditKeys {
  return {
    canUndo: true,
    canRedo: true,
    undo: vi.fn(),
    redo: vi.fn(),
    copy: vi.fn(),
    cut: vi.fn(),
    paste: vi.fn(async () => {}),
    busy: false,
    clear: vi.fn(),
    flipLayer: vi.fn(),
    ...over,
  };
}

export function selectKeys(over: Partial<SelectKeys> = {}): SelectKeys {
  return {
    selection: null,
    canvas: { w: 4, h: 4 },
    selectAll: vi.fn(),
    deselect: vi.fn(),
    setSelectionMask: vi.fn(),
    ...over,
  };
}

export function imageKeys(over: Partial<ImageKeys> = {}): ImageKeys {
  return {
    canvasBg: null,
    openImageSize: vi.fn(),
    openCanvasSize: vi.fn(),
    tightenCanvas: vi.fn(),
    openAiOutpaint: vi.fn(),
    setCanvasBg: vi.fn(),
    pickCustomBg: vi.fn(),
    ...over,
  };
}

export function layerKeys(over: Partial<LayerKeys> = {}): LayerKeys {
  return {
    layer: layerOf(),
    maskEditId: null,
    busy: false,
    canMergeDown: true,
    addBlankLayer: vi.fn(),
    addCurveLayer: vi.fn(),
    duplicate: vi.fn(),
    remove: vi.fn(),
    mergeDown: vi.fn(),
    moveOrder: vi.fn(),
    toggleVisible: vi.fn(),
    toggleLock: vi.fn(),
    addMask: vi.fn(),
    removeMask: vi.fn(),
    toggleMaskEnabled: vi.fn(),
    setMaskEdit: vi.fn(),
    editCurve: vi.fn(),
    rasterizeSmartLayer: vi.fn(),
    rasterizeTextLayer: vi.fn(),
    panelData: {
      doc: emptyDoc(8, 8),
      buffers: new Map(),
      masks: new Map(),
      loadErrors: new Map(),
      pixelVersion: 0,
      onRetryLoad: vi.fn(),
      onSelect: vi.fn(),
      onRename: vi.fn(),
      onOpacity: vi.fn(),
      docEdit: { view: vi.fn(), commit: vi.fn() },
      onInteractionChange: vi.fn(),
    },
    ...over,
  };
}

export function viewKeys(over: Partial<ViewKeys> = {}): ViewKeys {
  return {
    zoomSteps: [0.25, 0.5, 1, 2],
    zoom: 1,
    fitWindow: vi.fn(),
    setZoom: vi.fn(),
    rulerVisible: true,
    setRulerVisible: vi.fn(),
    guidesVisible: true,
    setGuidesVisible: vi.fn(),
    hasGuides: true,
    clearGuides: vi.fn(),
    gridEnabled: false,
    setGridEnabled: vi.fn(),
    tileMode: false,
    setTileMode: vi.fn(),
    isMaskEditing: true,
    maskOverlay: true,
    setMaskOverlay: vi.fn(),
    ...over,
  };
}

export function aiKeys(over: Partial<AiKeys> = {}): AiKeys {
  return { hasMaskOnSelected: true, openRemoveSplit: vi.fn(), openInpaint: vi.fn(), ...over };
}
