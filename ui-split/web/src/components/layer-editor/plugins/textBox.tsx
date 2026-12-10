import type { EditorLayer, TextParams } from "../../../image/layerDoc";
import type { PluginContribution } from "../shell/contract";
import { TextBoxOverlay } from "../text-box/TextBoxOverlay";

/**
 * 文本框插件（H 包）：只在**选中的文字层**上登记文本框叠加层（虚线框 + 八个手柄），
 * 未选中的文字层不画，免得满屏框。拖手柄写回走 patchText（属性面板改框数值同一入口）。
 *
 * 登记顺序放在拆 UI 叠加层之后，使手柄压在元素框上方、点手柄不会被元素框截走。
 */
export function useTextBoxPlugin(keys: {
  /** 选中层；非文字层 / 不可见 / 无文字属性 = 不登记。 */
  layer: EditorLayer | undefined;
  patchText: (layerId: string, patch: Partial<TextParams>) => Promise<boolean>;
}): PluginContribution {
  const { layer, patchText } = keys;
  if (!layer || layer.kind !== "text" || !layer.text || layer.visible === false) return {};
  const id = layer.id;
  const text = layer.text;
  const locked = !!layer.locked;
  return {
    overlays: [
      {
        id: "textBox",
        render: ({ toScreen, zoom }) => (
          <TextBoxOverlay
            key={id}
            box={text.box}
            fit={text.fit}
            locked={locked}
            toScreen={toScreen}
            zoom={zoom}
            commit={(box) => patchText(id, { box })}
          />
        ),
      },
    ],
  };
}
