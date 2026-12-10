// 确定性图像滤镜（纯代码、可重跑、非破坏）。源节点上的活配方：只做实时预览；派生时烙成下游子节点（useFilterStack.commit）。
// 抠图与像素化都不在这里——它们已收编进后端（/api/matting、/api/pixelize），前端只留参数面板。
import { msg } from "../i18n/messages";

export type FilterType = "grayscale" | "brightness" | "threshold" | "mirror";

export interface Filter {
  id: string;
  type: FilterType;
  amount: number;
}

export const FILTER_META: Record<
  FilterType,
  { label: string; min: number; max: number; def: number; unit: string; toggle?: boolean }
> = {
  grayscale: { get label() { return msg().misc.image.filter.grayscale; }, min: 0, max: 100, def: 100, unit: "%" },
  brightness: { get label() { return msg().misc.image.filter.brightness; }, min: -100, max: 100, def: 0, unit: "" },
  threshold: { get label() { return msg().misc.image.filter.threshold; }, min: 0, max: 255, def: 128, unit: "" },
  mirror: { get label() { return msg().misc.image.filter.mirror; }, min: 0, max: 1, def: 1, unit: "", toggle: true },
};

export const FILTER_ORDER: FilterType[] = ["grayscale", "brightness", "threshold", "mirror"];

const clamp255 = (v: number): number => (v < 0 ? 0 : v > 255 ? 255 : v);


export function renderFiltered(
  base: CanvasImageSource,
  w: number,
  h: number,
  filters: Filter[]
): HTMLCanvasElement {
  const canvas = document.createElement("canvas");
  canvas.width = Math.max(1, w);
  canvas.height = Math.max(1, h);
  const ctx = canvas.getContext("2d");
  if (!ctx) return canvas;
  ctx.imageSmoothingEnabled = false;
  ctx.drawImage(base, 0, 0, canvas.width, canvas.height);
  for (const f of filters) applyOne(canvas, ctx, f);
  return canvas;
}

function applyOne(canvas: HTMLCanvasElement, ctx: CanvasRenderingContext2D, f: Filter): void {
  if (f.type === "mirror") {
    if (f.amount < 1) return;
    const tmp = document.createElement("canvas");
    tmp.width = canvas.width;
    tmp.height = canvas.height;
    const tctx = tmp.getContext("2d");
    if (!tctx) return;
    tctx.drawImage(canvas, 0, 0);
    ctx.save();
    ctx.clearRect(0, 0, canvas.width, canvas.height);
    ctx.translate(canvas.width, 0);
    ctx.scale(-1, 1);
    ctx.imageSmoothingEnabled = false;
    ctx.drawImage(tmp, 0, 0);
    ctx.restore();
    return;
  }
  const img = ctx.getImageData(0, 0, canvas.width, canvas.height);
  const d = img.data;
  if (f.type === "grayscale") {
    const amt = f.amount / 100;
    for (let i = 0; i < d.length; i += 4) {
      const g = 0.299 * d[i] + 0.587 * d[i + 1] + 0.114 * d[i + 2];
      d[i] += (g - d[i]) * amt;
      d[i + 1] += (g - d[i + 1]) * amt;
      d[i + 2] += (g - d[i + 2]) * amt;
    }
  } else if (f.type === "brightness") {
    const b = f.amount * 2.55;
    for (let i = 0; i < d.length; i += 4) {
      d[i] = clamp255(d[i] + b);
      d[i + 1] = clamp255(d[i + 1] + b);
      d[i + 2] = clamp255(d[i + 2] + b);
    }
  } else if (f.type === "threshold") {
    const t = f.amount;
    for (let i = 0; i < d.length; i += 4) {
      const lum = 0.299 * d[i] + 0.587 * d[i + 1] + 0.114 * d[i + 2];
      const v = lum >= t ? 255 : 0;
      d[i] = d[i + 1] = d[i + 2] = v;
    }
  }
  ctx.putImageData(img, 0, 0);
}
