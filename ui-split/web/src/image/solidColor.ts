import { SOLID_COLOR } from "../config/settings";
import { msg } from "../i18n/messages";

/**
 * 解析生成比例（"16:9" / "9:16" / "1:1"）为宽/高比值；解析失败回退 fallback。
 * 本产品不携带画布 graph 层，这个小解析器随纯色图模块自持（语义与旧产品 aspectRatioOf 同口径）。
 */
function aspectRatioOf(aspect: string | undefined, fallback: number): number {
  const m = /^(\d+(?:\.\d+)?)\s*:\s*(\d+(?:\.\d+)?)$/.exec((aspect ?? "").trim());
  if (!m) return fallback;
  const w = Number(m[1]);
  const h = Number(m[2]);
  return w > 0 && h > 0 ? w / h : fallback;
}

/**
 * 纯色图像素尺寸：按比例锁定，长边见 settings.json → solidColor.longSidePx
 *（默认 1920，便于作剪辑台/画板背景：16:9 → 1920×1080）。
 */
export function solidPixelSize(aspect: string | undefined, longSide = SOLID_COLOR.longSidePx): { width: number; height: number } {
  const ratio = aspectRatioOf(aspect, 1);
  const side = Math.max(1, Math.round(longSide));
  if (ratio >= 1) {
    return { width: side, height: Math.max(1, Math.round(side / ratio)) };
  }
  return { width: Math.max(1, Math.round(side * ratio)), height: side };
}

/** 规范化为 #rrggbb（小写）；非法则回落默认色。 */
export function normalizeSolidColor(color: string | undefined, fallback = SOLID_COLOR.defaultColor): string {
  const raw = (color ?? "").trim();
  if (/^#[0-9a-fA-F]{6}$/.test(raw)) return raw.toLowerCase();
  if (/^#[0-9a-fA-F]{3}$/.test(raw)) {
    const r = raw[1];
    const g = raw[2];
    const b = raw[3];
    return `#${r}${r}${g}${g}${b}${b}`.toLowerCase();
  }
  return fallback.toLowerCase();
}

/**
 * 前端 canvas 画一张不透明纯色 PNG，返回字节（再经 persistLocalImage 登记）。
 * 不走 AI 生成；产物与上传图同口径（ref_ 登记，不标「AI生成」）。
 */
export async function createSolidColorPng(
  color: string,
  width: number,
  height: number
): Promise<ArrayBuffer> {
  const w = Math.max(1, Math.round(width));
  const h = Math.max(1, Math.round(height));
  const fill = normalizeSolidColor(color);
  const canvas = document.createElement("canvas");
  canvas.width = w;
  canvas.height = h;
  const ctx = canvas.getContext("2d");
  if (!ctx) throw new Error(msg().misc.image.canvas2dUnavailable);
  ctx.fillStyle = fill;
  ctx.fillRect(0, 0, w, h);
  const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, "image/png"));
  if (!blob) throw new Error(msg().misc.image.solidEncodeFailed);
  return blob.arrayBuffer();
}
