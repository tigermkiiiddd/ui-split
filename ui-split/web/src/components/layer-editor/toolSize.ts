import { LAYER_EDITOR } from "../../config/settings";
import type { PaintPrefsBundle } from "../../image/pencil";

/**
 * 「笔刷大小」的唯一出处：哪个工具有大小、大小存在哪、范围是多少、怎么写回。
 * 选项栏尺寸控件、光标圈预览、`[` `]` 快捷键都经这里读写，不各自判断工具。
 *
 * 存储口径：铅笔 = `brushSize`（方形边长）；画笔/橡皮 = `paint.brush.size` / `paint.eraser.size`（圆刷直径）。
 */

/** 有「笔刷大小」概念的工具。 */
export type SizedTool = "pencil" | "brush" | "eraser";

export function isSizedTool(tool: string): tool is SizedTool {
  return tool === "pencil" || tool === "brush" || tool === "eraser";
}

/** 编辑器里与笔刷大小相关的那部分状态。 */
interface SizeState {
  brushSize: number;
  paint: PaintPrefsBundle;
}

/** 当前工具的笔刷大小与合法范围（画布像素）；工具没有大小概念 = null。 */
export function toolSizeOf(tool: string, state: SizeState): { size: number; min: number; max: number } | null {
  if (!isSizedTool(tool)) return null;
  if (tool === "pencil") {
    return { size: state.brushSize, min: LAYER_EDITOR.pencilMinPx, max: LAYER_EDITOR.pencilMaxPx };
  }
  return {
    size: state.paint[tool].size,
    min: LAYER_EDITOR.paintMinPx,
    max: LAYER_EDITOR.paintMaxPx,
  };
}

/**
 * 把当前工具的笔刷大小改成 next（夹进该工具的合法范围并取整）。
 * 返回要写回的状态补丁：铅笔 = { brushSize }，画笔/橡皮 = { paint }（新对象，只动对应那一份的 size）；
 * 工具没有大小概念 = null。
 */
export function withToolSize(
  tool: string,
  state: SizeState,
  next: number
): { brushSize: number } | { paint: PaintPrefsBundle } | null {
  const range = toolSizeOf(tool, state);
  if (!range || !isSizedTool(tool)) return null;
  const size = Math.max(range.min, Math.min(range.max, Math.round(next)));
  if (tool === "pencil") return { brushSize: size };
  return { paint: { ...state.paint, [tool]: { ...state.paint[tool], size } } };
}
