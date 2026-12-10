/**
 * 蒙版裁切的唯一实现：把一层缓冲的源区（缓冲像素坐标 sx/sy/sw/sh）按蒙版裁好，
 * 产出一块**缓冲原分辨率**的 sw×sh canvas。
 *
 * 画布预览（LayerStage）与导出合成（layerCompose）都用它：先在缓冲分辨率下裁，
 * 再用与无蒙版时**完全相同**的「源矩形 → 目标矩形」铺出去——开 / 关蒙版不会让任何像素换落点。
 * （此前预览把蒙版裁在屏幕 CSS 像素大小的临时画布上再贴回，像素网格相位与直接绘制不同、
 * 临时画布宽度向上取整又被压回小数宽，开关蒙版时画面会左右跳 1 个屏幕像素，高分屏下还掉分辨率。）
 *
 * 蒙版与缓冲尺寸不同时按比例拉伸对齐（编辑期两者同尺寸，此时就是 1:1）。
 * `fill` 给出 = 不取缓冲像素、用纯色铺底（蒙版编辑态的绿色遮罩层用 destination-out 抠出遮蔽区）。
 */
import { msg } from "../i18n/messages";

export function maskedRegion(
  buf: HTMLCanvasElement,
  mask: HTMLCanvasElement,
  sx: number,
  sy: number,
  sw: number,
  sh: number,
  opts: { op?: "destination-in" | "destination-out"; fill?: string } = {}
): HTMLCanvasElement {
  const out = document.createElement("canvas");
  out.width = Math.max(1, sw);
  out.height = Math.max(1, sh);
  const ctx = out.getContext("2d");
  if (!ctx) throw new Error(msg().misc.image.canvas2dUnavailable);
  ctx.imageSmoothingEnabled = false;
  if (opts.fill !== undefined) {
    ctx.fillStyle = opts.fill;
    ctx.fillRect(0, 0, out.width, out.height);
  } else {
    ctx.drawImage(buf, sx, sy, sw, sh, 0, 0, sw, sh);
  }
  const mkX = mask.width / buf.width;
  const mkY = mask.height / buf.height;
  // 尺寸相同时是 1:1 拷贝，平滑与否无差别；不同尺寸拉伸时用平滑，避免蒙版边缘出锯齿
  ctx.imageSmoothingEnabled = mkX !== 1 || mkY !== 1;
  ctx.globalCompositeOperation = opts.op ?? "destination-in";
  ctx.drawImage(mask, sx * mkX, sy * mkY, sw * mkX, sh * mkY, 0, 0, sw, sh);
  ctx.globalCompositeOperation = "source-over";
  return out;
}
