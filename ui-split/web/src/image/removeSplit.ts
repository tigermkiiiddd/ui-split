import { api } from "../api";
import { msg } from "../i18n/messages";

export interface RemoveSplitPayload {
  layerId: string;
  layerUrl?: string;
  sourceRef?: string;
  maskUrl?: string;
  maskRef?: string;
  imageBase64?: string;
  sourceBase64?: string;
  maskBase64?: string;
  prompt?: string;
  cutoutPrompt?: string;
  maxSampleEdge?: number;
  colorRestore?: number;
  cutoutColorRestore?: number;
  maskFill?: boolean;
  /** 背景修复链蒙版外扩倍数（能力不支持时不传）。 */
  removeCropExpand?: number;
  /** 抠图链蒙版外扩倍数（能力不支持时不传）。 */
  cutoutCropExpand?: number;
  bbox?: { x: number; y: number; w: number; h: number };
  /** 界面 id：任务通道的寻址身份（产物按 screen 关联）。 */
  screenId?: string | null;
}

export interface RemoveSplitResponse {
  ok: boolean;
  backgroundVariantId?: string;
  cutoutVariantId?: string;
  repairedUrl?: string;
  repairedBase64?: string;
  cutoutUrl?: string;
  sourceUrl?: string;
  cutoutBase64?: string;
  width?: number;
  height?: number;
  cutoutWidth?: number;
  cutoutHeight?: number;
  srcW?: number;
  srcH?: number;
  bbox?: { x: number; y: number; w: number; h: number };
  smartParams?: Record<string, unknown>;
  error?: string;
}

export interface MaskSourceCanvas {
  width: number;
  height: number;
  getContext(
    contextId: string,
    options?: unknown
  ): { getImageData(sx: number, sy: number, sw: number, sh: number): { data: ArrayLike<number> } } | null;
}

export interface PixelBox {
  x: number;
  y: number;
  w: number;
  h: number;
}

/**
 * 在蒙版像素坐标里找被标记像素的外接框（蒙版像素系，无则 null）。
 * isMarked(r, alpha)：由调用方决定判据。**蒙版极性 = alpha=0 是涂过**（编辑器新建蒙版全白，
 * 黑笔 destination-out 把 alpha 削到 0），所以判据都是「alpha 低 = 选中」。
 */
export function findMaskPixelBox(
  mask: MaskSourceCanvas,
  isMarked: (r: number, alpha: number) => boolean
): PixelBox | null {
  if (!mask.width || !mask.height) return null;
  const ctx = mask.getContext("2d", { willReadFrequently: true });
  if (!ctx) return null;
  const data = ctx.getImageData(0, 0, mask.width, mask.height).data;

  let minX = mask.width;
  let minY = mask.height;
  let maxX = -1;
  let maxY = -1;

  for (let y = 0; y < mask.height; y += 1) {
    const rowOffset = y * mask.width * 4;
    for (let x = 0; x < mask.width; x += 1) {
      const idx = rowOffset + x * 4;
      if (isMarked(data[idx], data[idx + 3])) {
        if (x < minX) minX = x;
        if (x > maxX) maxX = x;
        if (y < minY) minY = y;
        if (y > maxY) maxY = y;
      }
    }
  }

  if (maxX < minX || maxY < minY) return null;
  return { x: minX, y: minY, w: maxX - minX + 1, h: maxY - minY + 1 };
}

/** 蒙版像素框 → 画布坐标系（与移除链的外接框同一套缩放映射）。 */
export function pixelBoxToDoc(
  box: PixelBox,
  maskW: number,
  maskH: number,
  layerRect: { x: number; y: number; w: number; h: number }
): PixelBox {
  const sx = layerRect.w / Math.max(1, maskW);
  const sy = layerRect.h / Math.max(1, maskH);
  return {
    x: Math.round(layerRect.x + box.x * sx),
    y: Math.round(layerRect.y + box.y * sy),
    w: Math.max(1, Math.round(box.w * sx)),
    h: Math.max(1, Math.round(box.h * sy)),
  };
}

/**
 * 从蒙版缓冲中探测被涂区域的外接矩形，并映射为画布坐标系。
 * 蒙版极性：**黑笔 = 不要 = 要改**，也就是 alpha 被削到 0 的像素才是目标区
 * （新建蒙版全白 alpha 255，黑笔走 destination-out）。所以判据是 alpha 低，不是高。
 */
export function findMaskBoundingBox(
  mask: MaskSourceCanvas,
  layerRect: { x: number; y: number; w: number; h: number }
): PixelBox | null {
  const box = findMaskPixelBox(mask, (_r, alpha) => alpha < 128); // 透明 = 涂过 = 要改
  return box ? pixelBoxToDoc(box, mask.width, mask.height, layerRect) : null;
}

/**
 * 蒙版外扩裁剪框（逐行照插件 GH_MaskCropV2 实现，输出尺寸=原像素、倍数取整=0）。
 * box：蒙版像素系外接框；imgW/imgH：蒙版像素尺寸；factor：外扩倍数。表达式顺序别改（浮点要与 Python 逐位一致）。
 */
export function expandCropBox(box: PixelBox, imgW: number, imgH: number, factor: number): PixelBox {
  const short = Math.min(box.w, box.h);
  const e = Math.trunc(short * (factor - 1.0)); // 与 Python int() 一致
  const top = Math.min(e, box.y);
  const bottom = Math.min(e, imgH - (box.y + box.h - 1) - 1);
  const left = Math.min(e, box.x);
  const right = Math.min(e, imgW - (box.x + box.w - 1) - 1);
  return { x: box.x - left, y: box.y - top, w: box.w + left + right, h: box.h + top + bottom };
}

/**
 * 调用后端移除+拆图二合一接口（/api/editor/remove-split）。
 */
export async function requestRemoveSplit(
  payload: RemoveSplitPayload
): Promise<RemoveSplitResponse> {
  const screenId = payload.screenId;
  const url = screenId
    ? `/api/editor/remove-split?screenId=${encodeURIComponent(screenId)}`
    : "/api/editor/remove-split";

  const bodyData = {
    ...payload,
    sourceBase64: payload.sourceBase64 || payload.imageBase64,
    sourceRef: payload.sourceRef || payload.layerUrl,
    maskRef: payload.maskRef || payload.maskUrl,
    maskBase64: payload.maskBase64,
  };

  const res = await api<RemoveSplitResponse & { backgroundVariantId?: string; cutoutVariantId?: string }>(
    url,
    {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(bodyData),
    }
  );
  if (res.error || (res.ok === false)) {
    throw new Error(res.error || msg().misc.image.aiRemoveSplitFailed);
  }
  // 补齐资产 URL 映射（变体 id 转为可直接加载的 /api/gen?id=…）
  if (res.backgroundVariantId && !res.repairedUrl) {
    res.repairedUrl = `/api/gen?id=${encodeURIComponent(res.backgroundVariantId)}`;
  }
  if (res.cutoutVariantId && !res.cutoutUrl) {
    res.cutoutUrl = `/api/gen?id=${encodeURIComponent(res.cutoutVariantId)}`;
    res.sourceUrl = res.cutoutUrl;
  }
  return { ...res, ok: true };
}
