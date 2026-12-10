import { fmt, msg } from "../../../i18n/messages";
import type { PluginContribution } from "../shell/contract";

/**
 * 导出 / 下载类命令（没有「文件」菜单，2026-11-29 用户定：藏二级菜单反人类）。
 *
 * - 「下载素材包」「导出工程」不进任何菜单，由编辑器顶栏右端的 CommandButton 直接渲染（同一份命令登记，单一实现）。
 * - 「导出智能对象高清」「重试载入失败图层」是选中/状态相关的上下文命令，登记在「图层」菜单。
 * - 不可用时命令置灰，hint 写清缺什么、怎么补——按钮常驻、条件透明。
 * - 导出 PSD 单独命令已删：PSD 是素材包的一部分。
 */
export function useFilePlugin(keys: {
  /** 载入失败的图层数 */
  failedLayerCount: number;
  /** 选中层是智能图层时的 id；不是 = null（导出高清只对智能图层有意义） */
  smartLayerId: string | null;
  exportSmartLayer: (id: string) => void;
  /** 导出工程文件（.uisp.zip 下载） */
  exportProjectFile: () => void;
  /** 导出素材包（zip：PSD + 每层独立 PNG + index.json 清单） */
  exportAssetPackage: () => void;
  /** 当前有没有真实界面身份（screenId 不是占位 "default"）。 */
  hasScreen: boolean;
  /** 当前版本的草稿是否已打开（导出都要版本身份）。 */
  hasDraft: boolean;
  retryFailedLayers: () => void;
}): PluginContribution {
  const {
    failedLayerCount,
    smartLayerId,
    exportSmartLayer,
    exportProjectFile,
    exportAssetPackage,
    hasScreen,
    hasDraft,
    retryFailedLayers,
  } = keys;
  const t = msg().layerEditor.plugins.file;
  return {
    commands: [
      {
        id: "file.exportAssetPackage",
        title: t.exportAssetPackage,
        enabled: hasScreen && hasDraft,
        hint: !hasScreen ? t.exportAssetPackageNoScreen
          : !hasDraft ? t.exportAssetPackageNoDraft
          : t.exportAssetPackageHint,
        run: exportAssetPackage,
      },
      {
        id: "file.exportProjectFile",
        title: t.exportProjectFile,
        enabled: hasScreen && hasDraft,
        hint: !hasScreen ? t.exportProjectFileNoScreen
          : !hasDraft ? t.exportProjectFileNoDraft
          : t.exportProjectFileHint,
        run: exportProjectFile,
      },
      {
        id: "file.exportSmart",
        title: t.exportSmart,
        hint: t.exportSmartHint,
        menu: { id: "layer", group: 7, order: 1 },
        hidden: smartLayerId === null,
        run: () => {
          if (smartLayerId !== null) exportSmartLayer(smartLayerId);
        },
      },
      {
        id: "file.retryFailedLayers",
        title: fmt(t.retryFailed, { count: failedLayerCount }),
        hint: t.retryFailedHint,
        menu: { id: "layer", group: 7, order: 2 },
        hidden: failedLayerCount === 0,
        run: retryFailedLayers,
      },
    ],
  };
}
