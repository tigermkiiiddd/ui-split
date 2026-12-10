/**
 * 图层文档 → PSD 文档树的**纯映射**（不碰 canvas、不碰下载，可单测）。
 *
 * 为什么单独成模块：PSD 是"层 + 像素 + 位置"的外部格式，映射规则（层序方向、不透明度、
 * 显隐、坐标平移、谁进 PSD 谁不进）全是会静默出错的地方——错了不会报错，只会导出一张
 * 层序颠倒或少了蒙版的图。把这层钉成纯函数，ag-psd 只做字节编码。
 *
 * 口径（与编辑器画布所见一致）：
 * - **层序**：文档 `layers` 是自下而上（index 0 最底）；PSD 的 `children` 是自下而上同名序
 *   （ag-psd 读写两侧都是这个方向，已实测往返）。所以这里**原样**按下标生成，不反转。
 * - **画布**：PSD 文档尺寸 = 画布尺寸；每层的矩形直接是 `left/top` + 像素宽高（PSD 允许负坐标出画布）。
 * - **不透明度 / 显隐**：原样带过去（不透明度 0..1）。
 * - **像素来源**：调用方给 `pixels`（layerId → 任意带 width/height/data 的 RGBA 缓冲）。
 *   曲线层没有像素，导出成 **PSD 曲线调整层**（`adjustment.type = 'curves'`，LUT 由
 *   `buildCurveLut` 现算，与画布预览/合成同一份数学）。
 * - **蒙版**：`maskApplies` 为真且给了蒙版像素 → 该层带 PSD 图层蒙版；停用的蒙版
 *   （maskDisabled）不参与显影，与画布一致地不导出。
 * - **隐藏层照样导出**（PSD 支持隐藏层，用户要的是工程不是合成图）；缺像素的层**明确报错**，
 *   不产出"少了几层"的假 PSD（§20）。
 */

import { buildCurveLut, isIdentityLut } from "./curves";
import { maskApplies, type EditorLayer, type LayerDoc } from "./layerDoc";
import { msg } from "../i18n/messages";

/** 一层像素（与 HTMLCanvasElement / ImageData 形状兼容的最小子集）。 */
export interface PsdPixel {
  width: number;
  height: number;
  data: Uint8ClampedArray | Uint8Array;
}

/** 蒙版像素（与像素同形；alpha / 灰度都按"0 = 遮、255 = 显"口径由调用方给成 RGBA 白+alpha）。 */
export interface PsdLayerMask {
  pixel: PsdPixel;
}

/** 映射输出的一层：位置 + 属性 + 像素 + 可选蒙版 / 曲线调整。 */
export interface PsdLayerNode {
  name: string;
  /** PSD 层矩形（文档坐标，允许负值） */
  left: number;
  top: number;
  right: number;
  bottom: number;
  /** 0..1 */
  opacity: number;
  hidden: boolean;
  /** 有像素的层（曲线层没有） */
  pixel?: PsdPixel;
  /** 图层蒙版（已按 maskApplies 判过） */
  mask?: PsdLayerMask;
  /** 曲线调整层：256 项 LUT（RGB 合成通道） */
  curvesLut?: Uint8Array;
}

export interface PsdDocumentNode {
  width: number;
  height: number;
  /** 自下而上（同 LayerDoc.layers 顺序） */
  layers: PsdLayerNode[];
}

/** 导出前置错误：某层像素未就绪 / 矩形退化（明确报错，绝不静默丢层）。 */
export class PsdExportError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "PsdExportError";
  }
}

function clamp01(v: number): number {
  if (!Number.isFinite(v)) return 1;
  return Math.min(1, Math.max(0, v));
}

/**
 * 文档 → PSD 文档树。
 *
 * `pixels` 与 `masks` 是编辑器缓冲（layerId → 像素）；曲线层不需要像素。
 * 隐藏层也导出（PSD 工程口径）；缺像素 = PsdExportError。
 */
export function buildPsdDocument(
  doc: LayerDoc,
  pixels: ReadonlyMap<string, PsdPixel>,
  masks?: ReadonlyMap<string, PsdPixel>
): PsdDocumentNode {
  const width = Math.max(1, Math.round(doc.canvas.w));
  const height = Math.max(1, Math.round(doc.canvas.h));

  const layers: PsdLayerNode[] = [];
  for (const layer of doc.layers) {
    layers.push(buildPsdLayer(layer, pixels, masks));
  }
  return { width, height, layers };
}

function buildPsdLayer(
  layer: EditorLayer,
  pixels: ReadonlyMap<string, PsdPixel>,
  masks?: ReadonlyMap<string, PsdPixel>
): PsdLayerNode {
  const kind = layer.kind ?? "pixel";
  const left = Math.round(layer.x);
  const top = Math.round(layer.y);
  const opacity = clamp01(layer.opacity);
  const hidden = layer.visible === false;

  if (kind === "curve") {
    const points = layer.curvePoints;
    const lut = points && points.length >= 2 ? buildCurveLut(points) : null;
    // 曲线层没有像素：矩形按文档层框（调整层本身不产像素，PSD 里也不需要像素）。
    const w = Math.max(0, Math.round(layer.w));
    const h = Math.max(0, Math.round(layer.h));
    return {
      name: layer.name,
      left,
      top,
      right: left + w,
      bottom: top + h,
      opacity,
      hidden,
      ...(lut && !isIdentityLut(lut) ? { curvesLut: lut } : {}),
    };
  }

  const pixel = pixels.get(layer.id);
  if (!pixel || pixel.width <= 0 || pixel.height <= 0) {
    throw new PsdExportError(
      // i18n-exempt: 异常文本，由调用方包进提示条文案（见 psdExport 的 catch）
      `图层「${layer.name}」像素未就绪，无法导出 PSD`
    );
  }

  const mask = maskApplies(layer) ? masks?.get(layer.id) : undefined;
  return {
    name: layer.name,
    left,
    top,
    // PSD 层矩形必须与像素尺寸严格一致：位置取层框左上角，宽高取**像素缓冲真实尺寸**
    // （缓冲才是像素真相；文档 w/h 是显示缩放后的框，这里不做变换）。
    right: left + pixel.width,
    bottom: top + pixel.height,
    opacity,
    hidden,
    pixel,
    ...(mask && mask.width > 0 && mask.height > 0 ? { mask: { pixel: mask } } : {}),
  };
}

/** 导出文件名（下载用）：层名无关，取界面/画布语义键 + .psd。 */
export function psdFileNameOf(base: string): string {
  const trimmed = (base || "").trim().replace(/[\\/:*?"<>|]+/g, "_");
  const stem = trimmed.length > 0 ? trimmed : msg().misc.image.psdDefaultName;
  return stem.toLowerCase().endsWith(".psd") ? stem : `${stem}.psd`;
}
