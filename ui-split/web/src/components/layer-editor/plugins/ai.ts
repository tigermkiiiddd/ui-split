import { msg } from "../../../i18n/messages";
import type { PluginContribution } from "../shell/contract";

/** 「AI」插件：AI 移除拆图 / AI 局部编辑。两者都按选中层的蒙版工作，没有蒙版就置灰。
 *  不进顶栏菜单（用户定稿 2026-11-11：去掉顶部菜单入口）；入口 = 图层右键菜单 + 画布蒙版任务条。 */
export function useAiPlugin(keys: {
  hasMaskOnSelected: boolean;
  openRemoveSplit: () => void;
  openInpaint: () => void;
}): PluginContribution {
  const { hasMaskOnSelected, openRemoveSplit, openInpaint } = keys;
  return {
    commands: [
      {
        id: "ai.removeSplit",
        title: msg().layerEditor.plugins.ai.removeSplit,
        hint: msg().layerEditor.plugins.ai.removeSplitHint,
        enabled: hasMaskOnSelected,
        run: openRemoveSplit,
      },
      {
        id: "ai.inpaint",
        title: msg().layerEditor.plugins.ai.inpaint,
        hint: msg().layerEditor.plugins.ai.inpaintHint,
        enabled: hasMaskOnSelected,
        run: openInpaint,
      },
    ],
  };
}
