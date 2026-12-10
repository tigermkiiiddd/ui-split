/**
 * PSD 导出：把 `<see cref="PsdDocumentNode"/>`（psdLayers 的纯映射产物）编成真正的 PSD 字节。
 *
 * 为什么在**前端**做（而不是后端）：PSD 要带每层像素，而这些像素此刻只在浏览器的 canvas 缓冲里
 * （草稿像素块是编辑中间态，版本图是塌陷图）；后端拿不到"用户正在看的这版层"的像素。
 * 用 `ag-psd`（MIT，纯 TypeScript，浏览器可直接跑）做字节编码，我们只负责映射规则
 * （psdLayers.ts，纯函数、有单测），不自己写 PSD 容器格式。
 *
 * 合成图（psd.imageData / canvas）**显式不写**：ag-psd 不会由层重算合成，写一份过期的合成
 * 反而让缩略图与层内容不一致；PSD 不要求合成数据即可打开（多数编辑器按层重算）。
 */

import { readPsd, writePsdUint8Array } from "ag-psd";
import type { Layer, PixelData, Psd } from "ag-psd";
import { buildPsdDocument, type PsdDocumentNode, type PsdLayerNode, type PsdPixel } from "./psdLayers";
import type { LayerDoc } from "./layerDoc";

/** canvas 缓冲 → 纯像素（读一次 imageData，之后 PSD 编码不碰 DOM）。 */
export function pixelOfCanvas(canvas: HTMLCanvasElement): PsdPixel {
  const ctx = canvas.getContext("2d", { willReadFrequently: true });
  if (!ctx) throw new Error("canvas 2d 上下文不可用，无法读取图层像素"); // i18n-exempt: 由调用方包装成提示条
  const image = ctx.getImageData(0, 0, canvas.width, canvas.height);
  return { width: image.width, height: image.height, data: image.data };
}

/**
 * 文档 + 编辑器缓冲 → 映射结果（读取 canvas 像素后交给纯映射）。
 * 调用方拿它做自检（层名/尺寸）或直接 encodePsd。
 */
export function buildNodeFromBuffers(
  doc: LayerDoc,
  buffers: ReadonlyMap<string, HTMLCanvasElement>,
  masks: ReadonlyMap<string, HTMLCanvasElement> = new Map()
): PsdDocumentNode {
  const pixels = new Map<string, PsdPixel>();
  for (const [id, canvas] of buffers) pixels.set(id, pixelOfCanvas(canvas));
  const maskPixels = new Map<string, PsdPixel>();
  for (const [id, canvas] of masks) maskPixels.set(id, pixelOfCanvas(canvas));
  return buildPsdDocument(doc, pixels, maskPixels);
}

/**
 * 文档 + 编辑器缓冲 → PSD 字节。
 *
 * `buffers` 是 layerId → 层像素 canvas，`masks` 是 layerId → 蒙版 canvas。
 * 缺像素层会抛 PsdExportError（不静默丢层，见 psdLayers.buildPsdDocument）。
 */
export function docToPsdBytes(
  doc: LayerDoc,
  buffers: ReadonlyMap<string, HTMLCanvasElement>,
  masks: ReadonlyMap<string, HTMLCanvasElement> = new Map()
): Uint8Array {
  return encodePsd(buildNodeFromBuffers(doc, buffers, masks));
}

/** 映射结果 → PSD 字节（测试直接喂映射结果，不走 canvas）。 */
export function encodePsd(node: PsdDocumentNode): Uint8Array {
  const psd: Psd = {
    width: node.width,
    height: node.height,
    // children 是自下而上（与 LayerDoc.layers 同向，已实测 ag-psd 读写往返一致）；不写合成图：层即真相。
    children: node.layers.map(toAgLayer),
  };
  // noBackground：最底层即使不透明也当普通层（本编辑器的层一律是层，没有 PSD 的"背景层"身份）。
  return writePsdUint8Array(psd, { noBackground: true });
}

function toAgLayer(layer: PsdLayerNode): Layer {
  const base: Layer = {
    name: layer.name,
    left: layer.left,
    top: layer.top,
    right: layer.right,
    bottom: layer.bottom,
    opacity: layer.opacity,
    hidden: layer.hidden,
  };
  if (layer.curvesLut) {
    // 曲线调整层：values = 每条通道 256 项 LUT（合成通道 + R/G/B 同一条主曲线，与编辑器 LUT 语义一致）。
    const lut = Array.from(layer.curvesLut);
    base.adjustment = { type: "curves", values: [lut, lut, lut, lut] };
    return base;
  }
  if (layer.pixel) {
    base.imageData = {
      width: layer.pixel.width,
      height: layer.pixel.height,
      data: layer.pixel.data,
    } as PixelData;
  }
  if (layer.mask) {
    base.mask = {
      left: layer.left,
      top: layer.top,
      right: layer.left + layer.mask.pixel.width,
      bottom: layer.top + layer.mask.pixel.height,
      // PSD 图层蒙版的通道是灰度（读第 0 通道）；编辑器蒙版是白+alpha 口径，取 R 即显影度。
      imageData: {
        width: layer.mask.pixel.width,
        height: layer.mask.pixel.height,
        data: layer.mask.pixel.data,
      } as PixelData,
    };
  }
  return base;
}

/**
 * 导出后自检：把刚写出的字节读回来，核对画布尺寸与层名序列。
 * 这不是"兜底修复"——读回失败就是写出失败，必须报错（§20：错误回到出错处）。
 */
export function verifyPsdBytes(bytes: Uint8Array, expected: { width: number; height: number; layerNames: string[] }): void {
  // 传 Uint8Array 而不是 bytes.buffer：writePsdUint8Array 返回内部大 buffer 的视图，整 buffer 读会多读尾部未写区域。
  const psd = readPsd(bytes, { skipCompositeImageData: true, skipLayerImageData: true, skipThumbnail: true });
  if (psd.width !== expected.width || psd.height !== expected.height) {
    throw new Error(`PSD 写回自检失败：尺寸 ${psd.width}x${psd.height} ≠ 期望 ${expected.width}x${expected.height}`); // i18n-exempt: 由调用方包装成提示条
  }
  const names = (psd.children ?? []).map((c) => c.name ?? "");
  // PSD 的图层信息段不允许 0 层：空文档写盘时 ag-psd 补一个**无名、无像素**的占位层。
  // 这不是我们伪造的内容层，是格式要求——只在这种情况下放宽比对（其余一律严格）。
  const paddedEmpty =
    expected.layerNames.length === 0 &&
    names.length === 1 &&
    names[0] === "" &&
    !psd.children![0].imageData;
  if (paddedEmpty) return;
  if (names.length !== expected.layerNames.length || names.some((n, i) => n !== expected.layerNames[i])) {
    throw new Error(`PSD 写回自检失败：层 ${JSON.stringify(names)} ≠ 期望 ${JSON.stringify(expected.layerNames)}`); // i18n-exempt: 由调用方包装成提示条
  }
}
