import { maskApplies, type EditorLayer, type LayerDoc } from "./layerDoc";
import { applyCurveToImageData, buildCurveLut, isIdentityLut } from "./curves";
import { DEFAULT_RESAMPLE_MODE, drawResampled, modeForDraw, type ResampleMode } from "./resample";
import { fetchImageBitmap } from "./pixelSource";
import { maskedRegion } from "./maskedRegion";
import { msg } from "../i18n/messages";
import { fmt } from "../i18n/format";

/**
 * 把若干「生成指导」层按层序叠到底图上，产出扁平 PNG（guidance 烙入用）。
 *
 * 只接受 guidance 层图引用：**蒙版是条件数据，不属于可烙入的彩色图层**，调用方负责过滤。
 * 用原尺寸直链（`/api/gen?id=…` 不带 w=），避免把预览缩略档烙成正式资产。
 */
export async function composeGuidancePngBytes(
  baseUrl: string,
  guidanceUrls: string[]
): Promise<ArrayBuffer> {
  if (!baseUrl) throw new Error(msg().misc.image.bakeNoBase);
  if (guidanceUrls.length === 0) throw new Error(msg().misc.image.bakeNoGuidance);
  const base = await fetchImageBitmap(baseUrl);
  const layers = [] as ImageBitmap[];
  try {
    for (const url of guidanceUrls) {
      if (!url) continue;
      layers.push(await fetchImageBitmap(url));
    }
    if (layers.length === 0) throw new Error(msg().misc.image.bakeNoAsset);
    const canvas = document.createElement("canvas");
    canvas.width = base.width;
    canvas.height = base.height;
    const ctx = canvas.getContext("2d");
    if (!ctx) throw new Error(msg().misc.image.canvas2dUnavailable);
    ctx.imageSmoothingEnabled = false;
    ctx.drawImage(base, 0, 0);
    for (const layer of layers) ctx.drawImage(layer, 0, 0, base.width, base.height);
    const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, "image/png"));
    if (!blob) throw new Error(msg().misc.image.bakeEncodeFailed);
    return blob.arrayBuffer();
  } finally {
    base.close();
    for (const layer of layers) layer.close();
  }
}

/**
 * 图层文档 → 扁平 PNG（合成为一张图，与画布同尺寸）。
 *
 * 像素来源是**编辑器的图层缓冲**（`layerPixels` 的 canvas），不是原始图片 URL：
 * 编辑过的层 URL 已经过期，用 URL 合成会静默导出编辑前的旧图。
 *
 * 为什么必须**拒绝**而不是"尽力而为"：这里有两条会静默出错的路径，任一发生都只能报错，
 * 不能返回一张看起来正常、实际缺图层的图（用户会拿它当成果继续往下走）：
 * 1. 某层缓冲还没建好（图未解码/载入失败）——跳过它等于偷偷吞掉一层内容；
 * 2. 层矩形宽度或高度退化到 0——画不出来，但图层列表里还在。
 */
export class MissingLayerImageError extends Error {
  constructor(public readonly layerName: string, reason: string) {
    super(fmt(msg().misc.image.missingLayerPixels, { name: layerName, reason }));
    this.name = "MissingLayerImageError";
  }
}

/** 导出尺寸夹取：画布最小 1px。 */
export function exportSizeOf(doc: LayerDoc): { w: number; h: number } {
  return { w: Math.max(1, Math.round(doc.canvas.w)), h: Math.max(1, Math.round(doc.canvas.h)) };
}

/** 有内容可导出的层（可见 + 有效矩形）。 */
export function exportableLayers(doc: LayerDoc): EditorLayer[] {
  return doc.layers.filter((l) => l.visible && l.w > 0 && l.h > 0);
}

/** 文档是否有任何可见内容（决定「保存」是否可用、是否提示空图）。 */
export function hasVisibleContent(doc: LayerDoc): boolean {
  return exportableLayers(doc).length > 0;
}

/**
 * 导出前的缓冲就绪检查（纯函数，不碰 canvas）。
 *
 * 返回尚未就绪的可见**像素层**清单（曲线层没有像素缓冲，天然就绪）。
 * 调用方在真正合成前先过这里：既用于禁用/提示按钮，
 * 也让"绝不静默丢层"这条规则可测（合成里同样会抛，但那里需要 canvas，测不到）。
 */
export function pendingLayerBuffers(
  doc: LayerDoc,
  buffers: ReadonlyMap<string, HTMLCanvasElement>
): EditorLayer[] {
  return exportableLayers(doc).filter((l) => (l.kind ?? "pixel") !== "curve" && !buffers.has(l.id));
}

/**
 * 合成 PNG 字节。
 *
 * `buffers` 是 layerId → 像素缓冲；`masks` 是 layerId → 图层蒙版缓冲（可选）。
 * 是否使用蒙版**只看文档**（`maskApplies`：挂了蒙版且没停用）：不满足的层即使 `masks` 里有缓冲也不取用
 * ——停用的蒙版不参与显影，保存出来的图与画布上看到的一致；
 * 满足而缺缓冲则按无蒙版导出（蒙版是编辑会话态，缺了不拦导出）。
 * 缺像素层所需缓冲即抛 `MissingLayerImageError`。
 * 缩放重采样：`resample` 只对**真的被缩放**的层生效（见 resample.modeForDraw），与舞台预览同一判据；
 * 缺省 = 邻近（像素画默认，硬边不糊）。
 *
 * 曲线层（kind=curve）在层序里就地生效：把已合成的画面整幅过一遍 LUT 再写回
 * ——与画布预览（LayerStage）同一语义，保存结果 = 所见。
 */
export async function composeDocPngBytes(
  doc: LayerDoc,
  buffers: ReadonlyMap<string, HTMLCanvasElement>,
  masks?: ReadonlyMap<string, HTMLCanvasElement>,
  resample: ResampleMode = DEFAULT_RESAMPLE_MODE
): Promise<ArrayBuffer> {
  const canvas = composeDocCanvas(doc, buffers, masks, resample);
  const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, "image/png"));
  if (!blob) throw new Error(msg().misc.image.compositeEncodeFailed);
  return blob.arrayBuffer();
}

/** 合成到 canvas 的选项：导出走默认（原尺寸、缺层即抛）；导航器缩略图走缩小 + 宽容。 */
export interface ComposeCanvasOptions {
  /**
   * 输出相对画布原尺寸的比例（缺省 1 = 导出口径）。≠1 时是**预览合成**：
   * 缩小用高质量插值、放大用邻近，不再看 `resample`（预览不承担「所见即保存」的像素级口径）。
   */
  scale?: number;
  /** 缺像素的层跳过而不是抛 MissingLayerImageError（缩略图口径；导出永远不宽容）。 */
  lenient?: boolean;
}

/**
 * 把文档合成成一块 canvas（导出 PNG 与导航器缩略图共用的唯一合成实现）。
 *
 * 语义见 `composeDocPngBytes`；`scale=1` 且非宽容时就是导出口径，逐像素同一结果。
 */
export function composeDocCanvas(
  doc: LayerDoc,
  buffers: ReadonlyMap<string, HTMLCanvasElement>,
  masks?: ReadonlyMap<string, HTMLCanvasElement>,
  resample: ResampleMode = DEFAULT_RESAMPLE_MODE,
  options: ComposeCanvasOptions = {}
): HTMLCanvasElement {
  const scale = options.scale && options.scale > 0 ? options.scale : 1;
  const preview = scale !== 1;
  const full = exportSizeOf(doc);
  const w = preview ? Math.max(1, Math.round(full.w * scale)) : full.w;
  const h = preview ? Math.max(1, Math.round(full.h * scale)) : full.h;
  const canvas = document.createElement("canvas");
  canvas.width = w;
  canvas.height = h;
  const ctx = canvas.getContext("2d");
  if (!ctx) throw new Error(msg().misc.image.canvas2dUnavailable);

  ctx.imageSmoothingEnabled = false;
  if (doc.canvas.bg) {
    ctx.fillStyle = doc.canvas.bg;
    ctx.fillRect(0, 0, w, h);
  }

  // 自下而上逐层画（数组顺序即层序，index 0 在底）
  for (const layer of exportableLayers(doc)) {
    if ((layer.kind ?? "pixel") === "curve") {
      applyCurveOnContext(ctx, layer, w, h);
      continue;
    }
    const buf = buffers.get(layer.id);
    if (!buf || !buf.width || !buf.height) {
      if (options.lenient) continue;
      throw new MissingLayerImageError(layer.name, buf ? msg().misc.image.reasonZeroSize : msg().misc.image.reasonNotLoaded);
    }
    const mask = maskApplies(layer) ? masks?.get(layer.id) : undefined;
    const mode: ResampleMode = preview
      ? (scale < 1 ? "bicubic" : "nearest")
      : layer.kind === "smart"
        ? (resample === "nearest" ? "bicubic" : resample)
        : modeForDraw(resample, buf.width, buf.height, layer.w, layer.h);
    const dx = layer.x * scale;
    const dy = layer.y * scale;
    const dw = layer.w * scale;
    const dh = layer.h * scale;
    drawPixelLayer(ctx, buf, mask, { x: dx, y: dy, w: dw, h: dh }, layer.opacity, mode);
  }
  ctx.globalAlpha = 1;
  return canvas;
}

/**
 * 把一个像素层画进上下文的目标矩形：蒙版（调用方已按 `maskApplies` 判过，传 undefined = 不用蒙版）
 * 先在缓冲原分辨率下 destination-in 裁成本层的 alpha，再按层不透明度整块铺进目标矩形。
 *
 * 这是**画面合成的唯一一段**：导出/缩略图（composeDocCanvas）与向下合并（LayerEditor.mergeDown）都调它，
 * 保证"合并后的像素 = 合并前画面上看到的样子"，不另写近似算法。
 */
export function drawPixelLayer(
  ctx: CanvasRenderingContext2D,
  buf: HTMLCanvasElement,
  mask: HTMLCanvasElement | undefined,
  rect: { x: number; y: number; w: number; h: number },
  opacity: number,
  mode: ResampleMode
): void {
  if (mask && mask.width && mask.height) {
    // 带蒙版：先在本层原始分辨率下做 destination-in（alpha 口径），再整块铺进目标矩形（与画布预览同一裁切实现）
    const tmp = maskedRegion(buf, mask, 0, 0, buf.width, buf.height);
    ctx.globalAlpha = clamp01(opacity);
    drawResampled(ctx, tmp, 0, 0, tmp.width, tmp.height, rect.x, rect.y, rect.w, rect.h, mode);
  } else {
    ctx.globalAlpha = clamp01(opacity);
    drawResampled(ctx, buf, 0, 0, buf.width, buf.height, rect.x, rect.y, rect.w, rect.h, mode);
  }
}

/**
 * 在一块 2d 上下文上就地应用曲线层：整幅快照 → 过 LUT → 写回。
 * 画布预览（LayerStage，视口快照）与导出合成（这里，整幅）共用同一份 LUT 数学
 * （buildCurveLut），两边的色彩结果必然一致；恒等曲线直接跳过。
 */
export function applyCurveOnContext(
  ctx: CanvasRenderingContext2D,
  layer: EditorLayer,
  w: number,
  h: number
): void {
  const pts = layer.curvePoints;
  if (!pts || pts.length < 2) return;
  const lut = buildCurveLut(pts);
  if (isIdentityLut(lut)) return;
  const tmp = document.createElement("canvas");
  tmp.width = w;
  tmp.height = h;
  const tctx = tmp.getContext("2d", { willReadFrequently: true });
  if (!tctx) return;
  tctx.drawImage(ctx.canvas, 0, 0);
  const img = tctx.getImageData(0, 0, w, h);
  applyCurveToImageData(img, lut);
  tctx.putImageData(img, 0, 0);
  ctx.drawImage(tmp, 0, 0);
}

function clamp01(v: number): number {
  if (!Number.isFinite(v)) return 1;
  return Math.min(1, Math.max(0, v));
}

/**
 * 把文档裁成"仅含可见内容"的最小画布（收紧画布）。
 *
 * 用途：用户把图画布留了大片空白时的收边操作。没有可见层时原样返回（不产出 0 尺寸画布）。
 * 图层坐标随之平移，视觉结果不变。
 */
export function tightenCanvas(doc: LayerDoc, padding = 0): LayerDoc {
  const layers = exportableLayers(doc);
  if (layers.length === 0) return doc;
  const pad = Math.max(0, Math.round(padding));
  const x0 = Math.min(...layers.map((l) => l.x));
  const y0 = Math.min(...layers.map((l) => l.y));
  const x1 = Math.max(...layers.map((l) => l.x + l.w));
  const y1 = Math.max(...layers.map((l) => l.y + l.h));
  const nx = x0 - pad;
  const ny = y0 - pad;
  const nw = Math.max(1, Math.round(x1 - x0 + pad * 2));
  const nh = Math.max(1, Math.round(y1 - y0 + pad * 2));
  return {
    ...doc,
    canvas: { ...doc.canvas, w: nw, h: nh },
    layers: doc.layers.map((l) => ({ ...l, x: l.x - nx, y: l.y - ny })),
  };
}
