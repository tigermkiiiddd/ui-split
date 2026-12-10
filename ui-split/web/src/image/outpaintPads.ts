/**
 * 量一张图四周的透明边距（像素）——**仅供界面展示**，权威判定在后端。
 *
 * 为什么前端也要量一次：AI 扩图面板要在提交前告诉用户「这次会补左右 64、上下 48」，
 * 而扩图量本身是后端从图里量的（不在请求里传值）。两边各量一次不影响正确性：
 * 后端那次才是真正喂给模型的，这里只负责让用户看清范围。
 *
 * 判据与后端一致：alpha 低于阈值算「透明」，取不透明像素的外接框，四条边各自算。
 */

/** 判定像素「不透明」的 alpha 下限（与后端 OutpaintAlphaThreshold 同值）。 */
const ALPHA_THRESHOLD = 8;

export interface OutpaintPadsLike {
  left: number;
  right: number;
  top: number;
  bottom: number;
}

/** 可量的画源：图片元素或已合成的画布（图层编辑器合成结果是 canvas，不是 img）。 */
export type OutpaintSource = HTMLImageElement | HTMLCanvasElement;

/** 量透明边距；全透明图返回 null（没有锚点，扩图无意义）。 */
export function measureOutpaintPads(source: OutpaintSource): OutpaintPadsLike | null {
  const isImg = source instanceof HTMLImageElement;
  const w = isImg ? source.naturalWidth : source.width;
  const h = isImg ? source.naturalHeight : source.height;
  if (w <= 0 || h <= 0) return null;
  const canvas = document.createElement("canvas");
  canvas.width = w;
  canvas.height = h;
  const ctx = canvas.getContext("2d", { willReadFrequently: true });
  if (!ctx) return null;
  ctx.drawImage(source, 0, 0);
  const { data } = ctx.getImageData(0, 0, w, h);

  let minX = w;
  let minY = h;
  let maxX = -1;
  let maxY = -1;
  for (let y = 0; y < h; y++) {
    for (let x = 0; x < w; x++) {
      if (data[(y * w + x) * 4 + 3] <= ALPHA_THRESHOLD) continue;
      if (x < minX) minX = x;
      if (y < minY) minY = y;
      if (x > maxX) maxX = x;
      if (y > maxY) maxY = y;
    }
  }
  if (maxX < 0) return null;
  return {
    left: minX,
    right: w - 1 - maxX,
    top: minY,
    bottom: h - 1 - maxY,
  };
}
