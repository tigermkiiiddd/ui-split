/**
 * 缩放重采样模式（PS「图像插值」口径）：缩放落进像素时用哪种插值。
 *
 * 三档与 Canvas 的平滑设置一一对应（单源在这里，别在组件里另写一份）：
 * - nearest  = 邻近（保留硬边，像素画默认）→ imageSmoothingEnabled = false
 * - bilinear = 双线性 → imageSmoothingEnabled = true + quality "low"
 * - bicubic  = 两次立方（平滑）→ imageSmoothingEnabled = true + quality "high"
 *   （浏览器的 "high" 质量档；不是自实现的逐像素双三次核，画质以浏览器实现为准）
 *
 * 一条口径贯穿预览与落地：编辑器舞台预览、整层合成导出、浮动块落定、向下合并都经
 * `modeForDraw` + `drawResampled`，所选模式在"看到的"和"存下的"之间不会分叉。
 */

import { msg } from "../i18n/messages";

export type ResampleMode = "nearest" | "bilinear" | "bicubic";

/** 下拉选项（顺序即界面顺序）。label 面向用户，hint 说明适用场景。 */
export const RESAMPLE_OPTIONS: { mode: ResampleMode; label: string; hint: string }[] = [
  {
    mode: "nearest",
    get label() { return msg().misc.image.resample.nearest.label; },
    get hint() { return msg().misc.image.resample.nearest.hint; },
  },
  {
    mode: "bilinear",
    get label() { return msg().misc.image.resample.bilinear.label; },
    get hint() { return msg().misc.image.resample.bilinear.hint; },
  },
  {
    mode: "bicubic",
    get label() { return msg().misc.image.resample.bicubic.label; },
    get hint() { return msg().misc.image.resample.bicubic.hint; },
  },
];

/** 默认 = 邻近：这是像素画工具，缩放不许悄悄糊掉硬边。 */
export const DEFAULT_RESAMPLE_MODE: ResampleMode = "nearest";

const RESAMPLE_KEY = "sprite-pipeline.le-resample.v1";

export function isResampleMode(v: unknown): v is ResampleMode {
  return v === "nearest" || v === "bilinear" || v === "bicubic";
}

/** 读偏好（localStorage 常驻，工具偏好跨文档跟随用户）；损坏或缺失 = 默认。 */
export function loadResampleMode(): ResampleMode {
  try {
    const raw = window.localStorage.getItem(RESAMPLE_KEY);
    return isResampleMode(raw) ? raw : DEFAULT_RESAMPLE_MODE;
  } catch {
    return DEFAULT_RESAMPLE_MODE;
  }
}

export function saveResampleMode(mode: ResampleMode): void {
  try {
    window.localStorage.setItem(RESAMPLE_KEY, mode);
  } catch {
    /* 存不下就算了：下次打开回到默认，不影响本次编辑 */
  }
}

/**
 * 某次绘制实际该用的模式：**只有真的发生缩放时才用所选模式**，等大小贴图一律邻近。
 * 为什么：舞台按视图缩放（zoom）显示时不是"图层缩放"，不该被插值糊掉；等大时邻近与插值
 * 结果本就相同，统一走邻近省心。预览与合成都用这一个判据，两边口径一致。
 */
export function modeForDraw(
  mode: ResampleMode,
  srcW: number,
  srcH: number,
  dstW: number,
  dstH: number
): ResampleMode {
  if (srcW === dstW && srcH === dstH) return "nearest";
  return mode;
}

/** 把模式写进 2d 上下文的平滑设置（每次绘制前显式设，不依赖上一次残留的状态）。 */
export function applyResampleSmoothing(ctx: CanvasRenderingContext2D, mode: ResampleMode): void {
  if (mode === "nearest") {
    ctx.imageSmoothingEnabled = false;
    return;
  }
  ctx.imageSmoothingEnabled = true;
  ctx.imageSmoothingQuality = mode === "bicubic" ? "high" : "low";
}

/** 按模式绘制一块源区域到目标矩形（9 参 drawImage 的统一入口）。绘完不复位平滑设置，调用方每次都会重设。 */
export function drawResampled(
  ctx: CanvasRenderingContext2D,
  src: CanvasImageSource,
  sx: number,
  sy: number,
  sw: number,
  sh: number,
  dx: number,
  dy: number,
  dw: number,
  dh: number,
  mode: ResampleMode
): void {
  applyResampleSmoothing(ctx, mode);
  ctx.drawImage(src, sx, sy, sw, sh, dx, dy, dw, dh);
}
