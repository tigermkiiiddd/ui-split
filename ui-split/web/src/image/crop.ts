/** 图像像素坐标下的裁剪/扩图矩形（含起点、宽高）。 */
import { msg } from "../i18n/messages";

export interface CropRect {
  x: number;
  y: number;
  w: number;
  h: number;
}

/**
 * 边缘吸附参数（裁剪/扩图通用）。
 * tol 为图像空间容差（屏幕容差按显示缩放换算）；edgesX/edgesY 为该轴上的优先吸附边（原图边缘）。
 */
export interface SnapSpec {
  step: number;
  tol: number;
  edgesX: number[];
  edgesY: number[];
}

/**
 * 单坐标吸附：先贴最近优先边（原图边缘），否则贴 step 整数倍（8 的倍数档位）；
 * 都不在容差内原样返回。等距时边缘优先。
 */
export function snapCoord(v: number, step: number, tol: number, edges: number[]): number {
  const m = Math.round(v / step) * step;
  const stepD = Math.abs(v - m);
  let eBest: number | null = null;
  let eD = tol;
  for (const e of edges) {
    const d = Math.abs(v - e);
    if (d <= eD) {
      eBest = e;
      eD = d;
    }
  }
  if (eBest !== null) return eBest;
  return stepD <= tol ? m : v;
}

/** 对矩形四边做吸附（先左/上后右/下，保证 w/h 不为负）。 */
export function snapRect(rect: CropRect, snap: SnapSpec | undefined): CropRect {
  if (!snap) return rect;
  const x1 = snapCoord(rect.x, snap.step, snap.tol, snap.edgesX);
  const y1 = snapCoord(rect.y, snap.step, snap.tol, snap.edgesY);
  const x2 = snapCoord(rect.x + rect.w, snap.step, snap.tol, snap.edgesX);
  const y2 = snapCoord(rect.y + rect.h, snap.step, snap.tol, snap.edgesY);
  return { x: x1, y: y1, w: Math.max(1, x2 - x1), h: Math.max(1, y2 - y1) };
}

/** 宽高比（w:h）；null = 自由框。 */
export type CropAspect = { w: number; h: number } | null;

export const CROP_ASPECT_PRESETS: { id: string; label: string; aspect: CropAspect }[] = [
  { id: "free", get label() { return msg().misc.image.cropFree; }, aspect: null },
  { id: "1:1", label: "1:1", aspect: { w: 1, h: 1 } },
  { id: "4:3", label: "4:3", aspect: { w: 4, h: 3 } },
  { id: "3:4", label: "3:4", aspect: { w: 3, h: 4 } },
  { id: "16:9", label: "16:9", aspect: { w: 16, h: 9 } },
  { id: "9:16", label: "9:16", aspect: { w: 9, h: 16 } },
];

/** 解析 "9:16" / "2.35:1" → CropAspect；非法返回 null。 */
export function parseAspectLabel(raw: string): CropAspect {
  const m = /^(\d+(?:\.\d+)?)\s*:\s*(\d+(?:\.\d+)?)$/.exec((raw ?? "").trim());
  if (!m) return null;
  const w = Number(m[1]);
  const h = Number(m[2]);
  if (!(w > 0) || !(h > 0)) return null;
  return { w, h };
}

function gcdInt(a: number, b: number): number {
  let x = Math.round(Math.abs(a));
  let y = Math.round(Math.abs(b));
  while (y) {
    const t = y;
    y = x % y;
    x = t;
  }
  return x || 1;
}

/**
 * 像素宽高 → 节点 aspect 标签（"9:16"）。
 * 优先贴合常用预设（误差 <1%）；否则约分；仍过大则缩到百以内。
 */
export function aspectLabelOf(pixelW: number, pixelH: number): string {
  const rw = Math.max(1, Math.round(pixelW));
  const rh = Math.max(1, Math.round(pixelH));
  const ratio = rw / rh;
  for (const p of CROP_ASPECT_PRESETS) {
    if (!p.aspect) continue;
    const pr = p.aspect.w / p.aspect.h;
    if (Math.abs(ratio - pr) / pr < 0.01) return p.id;
  }
  let aw = rw;
  let ah = rh;
  const g = gcdInt(aw, ah);
  aw = Math.round(aw / g);
  ah = Math.round(ah / g);
  if (aw > 100 || ah > 100) {
    const s = Math.max(aw, ah) / 100;
    aw = Math.max(1, Math.round(aw / s));
    ah = Math.max(1, Math.round(ah / s));
    const g2 = gcdInt(aw, ah);
    aw = Math.round(aw / g2);
    ah = Math.round(ah / g2);
  }
  return `${aw}:${ah}`;
}

/** 整图矩形（复原）。 */
export function fullCropRect(imgW: number, imgH: number): CropRect {
  return { x: 0, y: 0, w: Math.max(1, Math.round(imgW)), h: Math.max(1, Math.round(imgH)) };
}

/** 钳制到图像内，保证宽高 ≥ minSize。 */
export function clampCropRect(rect: CropRect, imgW: number, imgH: number, minSize = 8): CropRect {
  const iw = Math.max(1, Math.round(imgW));
  const ih = Math.max(1, Math.round(imgH));
  const min = Math.max(1, Math.min(minSize, iw, ih));
  let w = Math.round(rect.w);
  let h = Math.round(rect.h);
  w = Math.max(min, Math.min(w, iw));
  h = Math.max(min, Math.min(h, ih));
  let x = Math.round(rect.x);
  let y = Math.round(rect.y);
  x = Math.max(0, Math.min(x, iw - w));
  y = Math.max(0, Math.min(y, ih - h));
  return { x, y, w, h };
}

/** 图像内最大居中矩形，锁定宽高比。 */
export function maxCenteredAspectRect(imgW: number, imgH: number, aspect: { w: number; h: number }): CropRect {
  const iw = Math.max(1, imgW);
  const ih = Math.max(1, imgH);
  const ar = aspect.w / aspect.h;
  let w: number;
  let h: number;
  if (iw / ih >= ar) {
    h = ih;
    w = h * ar;
  } else {
    w = iw;
    h = w / ar;
  }
  return clampCropRect({ x: (iw - w) / 2, y: (ih - h) / 2, w, h }, iw, ih, 1);
}

/** 现有框调成指定比例的居中候选框（取能放进原框的比例尺寸，不钳制）；aspect=null 原样。 */
function centeredAspectRect(rect: CropRect, aspect: CropAspect): CropRect {
  if (!aspect) return rect;
  const ar = aspect.w / aspect.h;
  const cx = rect.x + rect.w / 2;
  const cy = rect.y + rect.h / 2;
  // 以当前短边侧为基，保证比例后仍尽量贴近原框
  let w = rect.w;
  let h = w / ar;
  if (h > rect.h) {
    h = rect.h;
    w = h * ar;
  }
  return { x: cx - w / 2, y: cy - h / 2, w, h };
}

/**
 * 把现有框改成指定比例：以中心为锚，尽量保住面积；放不下再缩进图像。
 * aspect=null 时原样钳制。
 */
export function applyAspectToCrop(
  rect: CropRect,
  imgW: number,
  imgH: number,
  aspect: CropAspect,
  minSize = 8
): CropRect {
  return clampCropRect(centeredAspectRect(rect, aspect), imgW, imgH, minSize);
}

/** 对角拖拽建框核心（锁比例时以起点为锚、沿拖拽方向展开；不钳制）。 */
function dragRectCore(x0: number, y0: number, x1: number, y1: number, aspect: CropAspect): CropRect {
  const left = Math.min(x0, x1);
  const top = Math.min(y0, y1);
  let w = Math.abs(x1 - x0);
  let h = Math.abs(y1 - y0);
  if (aspect) {
    const ar = aspect.w / aspect.h;
    if (w / Math.max(h, 1e-6) > ar) {
      h = w / ar;
    } else {
      w = h * ar;
    }
    return {
      x: x1 >= x0 ? x0 : x0 - w,
      y: y1 >= y0 ? y0 : y0 - h,
      w,
      h,
    };
  }
  return { x: left, y: top, w, h };
}

/** 从对角两点建框；可锁比例（以起点为锚，沿拖拽方向展开）；可吸附。 */
export function rectFromDrag(
  x0: number,
  y0: number,
  x1: number,
  y1: number,
  imgW: number,
  imgH: number,
  aspect: CropAspect,
  minSize = 8,
  snap?: SnapSpec
): CropRect {
  return clampCropRect(snapRect(dragRectCore(x0, y0, x1, y1, aspect), snap), imgW, imgH, minSize);
}

export type CropHandle = "nw" | "n" | "ne" | "e" | "se" | "s" | "sw" | "w" | "move";

/** 命中矩形的手柄（图像空间）：先八个角/边手柄，再框内 → "move"，其余 null。 */
export function hitTestRectHandle(
  rect: CropRect,
  x: number,
  y: number,
  handleSizeImg: number,
  padFactor = 1.2
): CropHandle | null {
  const hit = Math.max(1e-6, handleSizeImg) * padFactor;
  const { x: rx, y: ry, w, h } = rect;
  const pts: { id: CropHandle; px: number; py: number }[] = [
    { id: "nw", px: rx, py: ry },
    { id: "n", px: rx + w / 2, py: ry },
    { id: "ne", px: rx + w, py: ry },
    { id: "e", px: rx + w, py: ry + h / 2 },
    { id: "se", px: rx + w, py: ry + h },
    { id: "s", px: rx + w / 2, py: ry + h },
    { id: "sw", px: rx, py: ry + h },
    { id: "w", px: rx, py: ry + h / 2 },
  ];
  for (const p of pts) {
    if (Math.abs(x - p.px) <= hit && Math.abs(y - p.py) <= hit) return p.id;
  }
  if (x >= rx && x <= rx + w && y >= ry && y <= ry + h) return "move";
  return null;
}

/** 拖动手柄的几何核心（锁比例锚定 + 翻转修正；不钳制）。 */
export function resizeRectCore(
  rect: CropRect,
  handle: CropHandle,
  dx: number,
  dy: number,
  aspect: CropAspect
): CropRect {
  if (handle === "move") {
    return { x: rect.x + dx, y: rect.y + dy, w: rect.w, h: rect.h };
  }

  let { x, y, w, h } = rect;
  const right = x + w;
  const bottom = y + h;

  if (handle.includes("e")) w = right + dx - x;
  if (handle.includes("s")) h = bottom + dy - y;
  if (handle.includes("w")) {
    x = x + dx;
    w = right - x;
  }
  if (handle.includes("n")) {
    y = y + dy;
    h = bottom - y;
  }

  if (aspect) {
    const ar = aspect.w / aspect.h;
    // 角点：以对角为锚锁比例；边中：以对边中点为锚
    if (handle === "e" || handle === "w") {
      h = w / ar;
      y = rect.y + rect.h / 2 - h / 2;
    } else if (handle === "n" || handle === "s") {
      w = h * ar;
      x = rect.x + rect.w / 2 - w / 2;
    } else {
      // 角：以拖动为主轴（取变化更大的边）
      if (Math.abs(dx) * aspect.h >= Math.abs(dy) * aspect.w) {
        h = w / ar;
        if (handle.includes("n")) y = bottom - h;
      } else {
        w = h * ar;
        if (handle.includes("w")) x = right - w;
      }
    }
  }

  // 翻转修正（拖过对边）
  if (w < 0) {
    x += w;
    w = -w;
  }
  if (h < 0) {
    y += h;
    h = -h;
  }
  return { x, y, w, h };
}

/** 拖动手柄后的新矩形（image 坐标）；可吸附。 */
export function resizeCropRect(
  rect: CropRect,
  handle: CropHandle,
  dx: number,
  dy: number,
  imgW: number,
  imgH: number,
  aspect: CropAspect,
  minSize = 8,
  snap?: SnapSpec
): CropRect {
  return clampCropRect(snapRect(resizeRectCore(rect, handle, dx, dy, aspect), snap), imgW, imgH, minSize);
}

/**
 * 拖手柄后的新矩形（**只保证最小尺寸，不钳进任何边界**）。
 *
 * 与 resizeCropRect 的差别就是"钳不钳进图内"：裁剪框必须落在原图里，而图层变换可以
 * 拖出画布（画布外部分在导出时裁掉）——两者共用同一份手柄几何，只有钳制口径不同。
 */
export function resizeRectByHandle(
  rect: CropRect,
  handle: CropHandle,
  dx: number,
  dy: number,
  aspect: CropAspect,
  minSize = 8
): CropRect {
  const next = resizeRectCore(rect, handle, dx, dy, aspect);
  const min = Math.max(1, minSize);
  return { ...next, w: Math.max(min, next.w), h: Math.max(min, next.h) };
}

/** 是否实质等于整图（复原态 / 无需落盘）。 */
export function isFullCrop(rect: CropRect, imgW: number, imgH: number): boolean {
  return rect.x <= 0 && rect.y <= 0 && rect.w >= imgW && rect.h >= imgH;
}

/**
 * 按矩形裁出 PNG 字节（像素对齐，不插值放大）。
 * 调用方再 register → 孵化子节点。
 */
export async function cropImageToPng(image: HTMLImageElement, rect: CropRect): Promise<ArrayBuffer> {
  const src = clampCropRect(rect, image.naturalWidth, image.naturalHeight, 1);
  const canvas = document.createElement("canvas");
  canvas.width = src.w;
  canvas.height = src.h;
  const ctx = canvas.getContext("2d");
  if (!ctx) throw new Error(msg().misc.image.canvas2dUnavailable);
  ctx.imageSmoothingEnabled = false;
  ctx.drawImage(image, src.x, src.y, src.w, src.h, 0, 0, src.w, src.h);
  const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, "image/png"));
  if (!blob) throw new Error(msg().misc.image.cropEncodeFailed);
  return blob.arrayBuffer();
}

/* ===== 扩图（裁剪的逆操作）：框往外拉画布变大，原图完整保留，新区域透明。 ===== */

/**
 * 扩图框钳制：框必须完整包含原图（x≤0、y≤0、右/下边界盖过原图），单边不超 maxSide。
 * 超上限时从外侧收回，保持包含原图。
 */
export function clampExpandRect(rect: CropRect, imgW: number, imgH: number, maxSide = 4096): CropRect {
  const iw = Math.max(1, Math.round(imgW));
  const ih = Math.max(1, Math.round(imgH));
  const maxW = Math.max(iw, Math.round(maxSide));
  const maxH = Math.max(ih, Math.round(maxSide));
  let x = Math.min(0, Math.round(rect.x));
  let y = Math.min(0, Math.round(rect.y));
  let w = Math.max(iw, Math.round(rect.w));
  let h = Math.max(ih, Math.round(rect.h));
  if (x + w < iw) w = iw - x;
  if (y + h < ih) h = ih - y;
  if (w > maxW) {
    x = Math.max(x, iw - maxW);
    w = maxW;
  }
  if (h > maxH) {
    y = Math.max(y, ih - maxH);
    h = maxH;
  }
  return { x, y, w, h };
}

/** 现有框调成指定比例的外扩候选框（只放大不缩小，中心锚；不钳制）；aspect=null 原样。 */
function grownAspectRect(rect: CropRect, aspect: CropAspect): CropRect {
  if (!aspect) return rect;
  const ar = aspect.w / aspect.h;
  const cx = rect.x + rect.w / 2;
  const cy = rect.y + rect.h / 2;
  let w = rect.w;
  let h = w / ar;
  if (h < rect.h) {
    h = rect.h;
    w = h * ar;
  }
  return { x: cx - w / 2, y: cy - h / 2, w, h };
}

/** 把现有扩图框改成指定比例：中心锚只放大，钳回「包含原图 + 单边上限」。 */
export function applyAspectToExpand(
  rect: CropRect,
  imgW: number,
  imgH: number,
  aspect: CropAspect,
  maxSide = 4096
): CropRect {
  return clampExpandRect(grownAspectRect(rect, aspect), imgW, imgH, maxSide);
}

/** 锁比例时的扩图初始框：含原图的最小居中比例框。 */
export function minExpandAspectRect(imgW: number, imgH: number, aspect: { w: number; h: number }): CropRect {
  const iw = Math.max(1, Math.round(imgW));
  const ih = Math.max(1, Math.round(imgH));
  const ar = aspect.w / aspect.h;
  let w = iw;
  let h = iw / ar;
  if (h < ih) {
    h = ih;
    w = ih * ar;
  }
  return clampExpandRect({ x: (iw - w) / 2, y: (ih - h) / 2, w, h }, iw, ih);
}

/** 拖动手柄后的新扩图框（image 坐标）；可吸附。 */
export function resizeExpandRect(
  rect: CropRect,
  handle: CropHandle,
  dx: number,
  dy: number,
  imgW: number,
  imgH: number,
  aspect: CropAspect,
  maxSide = 4096,
  snap?: SnapSpec
): CropRect {
  return clampExpandRect(snapRect(resizeRectCore(rect, handle, dx, dy, aspect), snap), imgW, imgH, maxSide);
}

/** 四向外扩量（均 ≥0；全 0 = 未扩）。 */
export function expandPadsOf(rect: CropRect, imgW: number, imgH: number) {
  return {
    left: Math.max(0, -rect.x),
    top: Math.max(0, -rect.y),
    right: Math.max(0, rect.x + rect.w - imgW),
    bottom: Math.max(0, rect.y + rect.h - imgH),
  };
}

/** 扩图框是否与原图完全一致（未扩，无需落盘）。 */
export function isNoExpand(rect: CropRect, imgW: number, imgH: number): boolean {
  return (
    Math.round(rect.x) === 0 &&
    Math.round(rect.y) === 0 &&
    Math.round(rect.w) === Math.round(imgW) &&
    Math.round(rect.h) === Math.round(imgH)
  );
}

/**
 * 按扩图框导出 PNG：新画布 rect.w×rect.h，先铺背景色（bg=null 保持透明），再把原图完整画入。
 * 调用方再 register → 孵化子节点（与裁剪同口径）。
 */
export async function expandImageToPng(
  image: HTMLImageElement,
  rect: CropRect,
  bg: string | null = null
): Promise<ArrayBuffer> {
  const r = clampExpandRect(rect, image.naturalWidth, image.naturalHeight);
  const canvas = document.createElement("canvas");
  canvas.width = r.w;
  canvas.height = r.h;
  const ctx = canvas.getContext("2d");
  if (!ctx) throw new Error(msg().misc.image.canvas2dUnavailable);
  ctx.imageSmoothingEnabled = false;
  if (bg) {
    ctx.fillStyle = bg;
    ctx.fillRect(0, 0, r.w, r.h);
  }
  ctx.drawImage(image, -r.x, -r.y);
  const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, "image/png"));
  if (!blob) throw new Error(msg().misc.image.expandEncodeFailed);
  return blob.arrayBuffer();
}
