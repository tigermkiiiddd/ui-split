import { screenToDoc, type EditorView, type StageSize } from "./useEditorLoop";

/**
 * 导航器几何（纯函数，无 DOM）：缩略图尺寸、视口框、点击/拖动换算成视图中心。
 * 单独成文件是为了可测——错一格就是「点哪儿跳哪儿」对不上。
 */

export interface ThumbSize {
  /** 缩略图 CSS 宽高（整数像素）。 */
  w: number;
  h: number;
  /** 画布像素 → 缩略图像素 的比例。 */
  scale: number;
}

/** 把画布等比装进 maxPx 见方的盒子（小图允许放大，像素画 32×32 也要看得清）。 */
export function thumbSizeOf(canvas: { w: number; h: number }, maxPx: number): ThumbSize {
  const cw = Math.max(1, canvas.w);
  const ch = Math.max(1, canvas.h);
  const scale = Math.min(maxPx / cw, maxPx / ch);
  return {
    w: Math.max(1, Math.round(cw * scale)),
    h: Math.max(1, Math.round(ch * scale)),
    scale,
  };
}

export interface ThumbRect {
  x: number;
  y: number;
  w: number;
  h: number;
}

/**
 * 当前视口（舞台可见范围）在缩略图坐标里的矩形。可超出缩略图边界（视图平移到画布外时），
 * 由展示层 overflow:hidden 裁掉，不在这里夹——夹了会让框的大小随平移变化，失去「缩放多少」的信息。
 */
export function viewportRectOnThumb(view: EditorView, stage: StageSize, thumb: ThumbSize): ThumbRect {
  const tl = screenToDoc(view, stage, 0, 0);
  const br = screenToDoc(view, stage, stage.w, stage.h);
  return {
    x: tl.x * thumb.scale,
    y: tl.y * thumb.scale,
    w: (br.x - tl.x) * thumb.scale,
    h: (br.y - tl.y) * thumb.scale,
  };
}

/** 缩略图上的点（相对缩略图左上角的 CSS 像素）→ 画布坐标，夹进画布范围。 */
export function thumbPointToDoc(
  px: number,
  py: number,
  thumb: ThumbSize,
  canvas: { w: number; h: number }
): { x: number; y: number } {
  const x = Math.min(canvas.w, Math.max(0, px / thumb.scale));
  const y = Math.min(canvas.h, Math.max(0, py / thumb.scale));
  return { x, y };
}
