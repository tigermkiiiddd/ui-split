/**
 * 文字图层文本框的几何（纯函数，可单测）。
 *
 * 口径（与后端 TextRender.Place 同源）：
 * - 固定框（w/h 有值）= 框本身；
 * - 自动框（w/h 为 null）按墨迹尺寸：墨迹左上角恒等于框的 x/y（不论对齐，见 Place 的 `bw = ink.W` 分支），
 *   墨迹宽高取后端 fit 报告的 inkW/inkH。所以自动框画出的就是墨迹外接框，前端不需要墨迹在位图内的偏移。
 * - 拖动手柄只改框的 x/y/w/h，**不缩放文字、不改字号**；新框写回后由后端重新放置（前端不算对齐）。
 */
import { resizeRectByHandle, type CropHandle, type CropRect } from "../../../image/crop";
import type { TextBox, TextFit } from "../../../image/layerDoc";

/** 八个手柄（四角 + 四边中点）；不含整框平移。 */
export type TextBoxHandle = Exclude<CropHandle, "move">;

export const TEXT_BOX_HANDLES: readonly TextBoxHandle[] = ["nw", "n", "ne", "e", "se", "s", "sw", "w"];

/**
 * 文本框在画布上的矩形（画布像素）。与后端 `TextRender.Place` 的 `box.W ?? ink.W` 口径一致：
 * 缺省的宽/高取墨迹尺寸；墨迹尺寸无从得知（自动框且无 fit 报告）时返回 null，调用方不画。
 */
export function textBoxFrame(
  box: TextBox | null | undefined,
  fit: Pick<TextFit, "inkW" | "inkH"> | null | undefined
): CropRect | null {
  const b: TextBox = box ?? { x: 0, y: 0, w: null, h: null };
  const w = b.w ?? fit?.inkW;
  const h = b.h ?? fit?.inkH;
  if (w == null || h == null) return null;
  return { x: b.x, y: b.y, w, h };
}

/** 是否为自动框（宽或高任一缺省 = 按墨迹）。 */
export function isAutoTextBox(box: TextBox | null | undefined): boolean {
  return box == null || box.w == null || box.h == null;
}

/** 矩形 → 写回用的固定文本框（整数像素，w/h 皆有值，即脱离自动）。 */
export function textBoxFromFrame(rect: CropRect): TextBox {
  return { x: Math.round(rect.x), y: Math.round(rect.y), w: Math.round(rect.w), h: Math.round(rect.h) };
}

/**
 * 拖动手柄后的新框（整数像素）：对角/对边锚定（沿用裁剪同款手柄几何，翻转修正），
 * 边长不小于 minSize（画布像素）。dx/dy 为画布坐标位移（已按缩放换算）。
 */
export function resizeTextBoxFrame(base: CropRect, handle: TextBoxHandle, dx: number, dy: number, minSize: number): CropRect {
  const r = resizeRectByHandle(base, handle, dx, dy, null, minSize);
  return { x: Math.round(r.x), y: Math.round(r.y), w: Math.round(r.w), h: Math.round(r.h) };
}

/** 两矩形是否完全相同（整数像素口径）。 */
export function sameFrame(a: CropRect, b: CropRect): boolean {
  return a.x === b.x && a.y === b.y && a.w === b.w && a.h === b.h;
}

/** 八个手柄在画布坐标里的落点（四角 + 四边中点）。 */
export function textBoxHandlePoints(f: CropRect): { id: TextBoxHandle; x: number; y: number }[] {
  const cx = f.x + f.w / 2;
  const cy = f.y + f.h / 2;
  const r = f.x + f.w;
  const b = f.y + f.h;
  return [
    { id: "nw", x: f.x, y: f.y },
    { id: "n", x: cx, y: f.y },
    { id: "ne", x: r, y: f.y },
    { id: "e", x: r, y: cy },
    { id: "se", x: r, y: b },
    { id: "s", x: cx, y: b },
    { id: "sw", x: f.x, y: b },
    { id: "w", x: f.x, y: cy },
  ];
}
