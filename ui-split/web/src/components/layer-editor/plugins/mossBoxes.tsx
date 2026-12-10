import type { CanvasOverlayDef, PanelDef, PluginContribution } from "../shell/contract";
import { msg } from "../../../i18n/messages";
import { MossBoxesOverlay } from "../moss-boxes/MossBoxesOverlay";
import { MossBoxPanel } from "../moss-boxes/MossBoxPanel";
import type { MossBoxesState } from "../moss-boxes/useMossBoxes";

/**
 * MOSS 版面框插件：有 MOSS 版面（screens.layout_json）时登记。
 * - 叠加层：框画在画布上（在拆 UI 框之下），显隐看 state.showBoxes；框直接操作，无编辑模式；
 * - 面板：显示框时侧栏面板坞里的「MOSS 框」面板（加块 / 选中块字段 / 删除 / 上下层；未选中块时为整图描述与画风）。
 */
export function useMossBoxesPlugin(keys: { state: MossBoxesState; enabled: boolean }): PluginContribution {
  const { state, enabled } = keys;
  const doc = state.doc;
  const hasDoc = enabled && doc != null;
  const t = msg().layerEditor.plugins.mossBoxes;

  const overlays: CanvasOverlayDef[] =
    hasDoc && state.showBoxes
      ? [
          {
            id: "mossBoxes",
            render: ({ toScreen, zoom }) => <MossBoxesOverlay doc={doc!} state={state} toScreen={toScreen} zoom={zoom} />,
          },
        ]
      : [];

  const panels: PanelDef[] =
    hasDoc && state.showBoxes
      ? [
          {
            id: "mossBoxes",
            title: t.panelTitle,
            order: 45,
            render: () => <MossBoxPanel doc={doc!} state={state} />,
          },
        ]
      : [];

  return { overlays, panels };
}
