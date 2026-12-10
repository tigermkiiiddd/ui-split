import type { LayerDoc } from "../../image/layerDoc";
import { canvasResizeOffset, clampCanvasSide, DEFAULT_CANVAS_ANCHOR, resizeCanvasDoc, shiftGuides } from "../../image/canvasSize";
import type { Guide } from "../../image/guides";

/**
 * 后端定的画布尺寸 → 编辑器文档（纯函数，不进撤销栈）。
 * 这是后端状态的回灌（SSE screens 重取），不是用户操作：尺寸没变返回 null（什么都不做）；
 * 变了则按居中锚点改画布并平移图层、参考线（口径同画布大小，但不记历史）。
 */
export function syncedCanvasDoc(
  doc: LayerDoc,
  size: { w: number; h: number },
  guides: readonly Guide[]
): { doc: LayerDoc; guides: Guide[] } | null {
  const w = clampCanvasSide(size.w);
  const h = clampCanvasSide(size.h);
  if (doc.canvas.w === w && doc.canvas.h === h) return null;
  const { dx, dy } = canvasResizeOffset(doc.canvas, w, h, DEFAULT_CANVAS_ANCHOR);
  return {
    doc: resizeCanvasDoc(doc, w, h, DEFAULT_CANVAS_ANCHOR),
    guides: shiftGuides(guides, dx, dy, w, h),
  };
}

/**
 * 从界面 layoutJson 取 agent 定下的画布尺寸（结构化 LayoutDoc 的 width/height > 0 才算定了）。
 * layoutJson 在线上可能是原始 JSON 字符串、LayoutDoc 对象或 null；解析失败按「没定」处理，不抛错。
 */
export function agentCanvasSizeOf(layoutJson: unknown): { w: number; h: number } | null {
  let raw: unknown = layoutJson;
  if (typeof raw === "string") {
    try {
      raw = JSON.parse(raw);
    } catch {
      return null;
    }
  }
  if (!raw || typeof raw !== "object") return null;
  const { width, height } = raw as { width?: unknown; height?: unknown };
  if (typeof width !== "number" || typeof height !== "number") return null;
  if (!Number.isFinite(width) || !Number.isFinite(height) || !(width > 0) || !(height > 0)) return null;
  return { w: Math.round(width), h: Math.round(height) };
}
