/**
 * 尺寸轨迹：记录本次编辑里「画布大小 / 图像大小」把**打开时的整幅画面**搬到了哪。
 *
 * 为什么要记：序列帧编辑器只编一帧，但序列地基是"全部帧同尺寸"——改了这一帧的尺寸，
 * 保存时其余帧要按**同一变换**跟着改（与「全部帧裁剪/扩图」同口径）。变换从文档里直接读，
 * 所以跟着撤销/重做/草稿走，不另开状态。
 *
 * 口径与编辑器一致：画布大小只平移不裁像素、图像大小按两端取整缩放矩形，
 * 中间步骤不裁剪——最终一次性把原图画进 `rect`、按最终画布裁出。
 */

import type { LayerDoc } from "./layerDoc";
import type { ResampleMode } from "./resample";
import { drawResampled, modeForDraw } from "./resample";
import { scaleLayerRect } from "./imageSize";
import { msg } from "../i18n/messages";

export interface ResizeTrack {
  /** 打开时的画布尺寸（变换前） */
  origin: { w: number; h: number };
  /** 原整幅画面在当前画布里的位置与尺寸 */
  rect: { x: number; y: number; w: number; h: number };
  /** 最近一次图像大小用的重采样模式；没改过图像大小 = null */
  resample: ResampleMode | null;
}

function trackOf(doc: LayerDoc): ResizeTrack {
  return (
    doc.resizeTrack ?? {
      origin: { w: doc.canvas.w, h: doc.canvas.h },
      rect: { x: 0, y: 0, w: doc.canvas.w, h: doc.canvas.h },
      resample: null,
    }
  );
}

/** 画布大小：原画面随内容平移 dx/dy。 */
export function trackCanvasResize(doc: LayerDoc, dx: number, dy: number): ResizeTrack {
  const t = trackOf(doc);
  return { ...t, rect: { ...t.rect, x: t.rect.x + dx, y: t.rect.y + dy } };
}

/** 图像大小：原画面矩形按画布比例缩放（与图层矩形同一取整），记下模式。 */
export function trackImageResize(doc: LayerDoc, newW: number, newH: number, mode: ResampleMode): ResizeTrack {
  const t = trackOf(doc);
  const sx = newW / Math.max(1, doc.canvas.w);
  const sy = newH / Math.max(1, doc.canvas.h);
  return { ...t, rect: scaleLayerRect(t.rect, sx, sy), resample: mode };
}

/** 本次编辑是否改过尺寸（画布或画面位置变了）。 */
export function resizeChanged(doc: LayerDoc): boolean {
  const t = doc.resizeTrack;
  if (!t) return false;
  const r = t.rect;
  return (
    doc.canvas.w !== t.origin.w ||
    doc.canvas.h !== t.origin.h ||
    r.x !== 0 ||
    r.y !== 0 ||
    r.w !== t.origin.w ||
    r.h !== t.origin.h
  );
}

/** 把同一变换套到另一张图上（序列其余帧），输出最终画布尺寸的 PNG。 */
export async function replayResizeToPng(
  image: HTMLImageElement,
  track: ResizeTrack,
  canvasW: number,
  canvasH: number
): Promise<ArrayBuffer> {
  const canvas = document.createElement("canvas");
  canvas.width = canvasW;
  canvas.height = canvasH;
  const ctx = canvas.getContext("2d");
  if (!ctx) throw new Error(msg().misc.image.canvas2dUnavailable);
  const sw = image.naturalWidth;
  const sh = image.naturalHeight;
  const r = track.rect;
  drawResampled(ctx, image, 0, 0, sw, sh, r.x, r.y, r.w, r.h, modeForDraw(track.resample ?? "nearest", sw, sh, r.w, r.h));
  const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, "image/png"));
  if (!blob) throw new Error(msg().misc.image.frameResizeEncodeFailed);
  return blob.arrayBuffer();
}
