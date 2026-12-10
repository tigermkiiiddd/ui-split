/**
 * 编辑器选区模型：矩形选区 或 逐像素掩码选区（魔棒产物）。
 *
 * 为什么是"或"而不是"只有矩形"：魔棒选的是任意形状、且**边缘可带半透明**
 * （PS 的反锯齿选区：拷贝/删除时边缘像素按选中比例参与）——矩形表达不了。
 * 为什么保留矩形：框选/全选/橡皮筋的世界还是矩形，拖框、吸附、挪框那套交互全建立在矩形上；
 * 硬改成"一切皆掩码"会把这整套拖成逐像素运算，没必要。
 *
 * 两条铁律：
 * 1. 掩码永远活在**画布坐标**（与矩形选区同一空间，尺寸 = 画布 w×h）；
 *    落到具体图层的缓冲前必须过比例换算（同 layerPixels 的两级坐标口径）。
 * 2. 掩码 alpha 0..255：255 = 全选，0 = 不选，中间 = 半透明选区（软边）。
 *    所有"作用选区"的操作（拷贝/删除/落墨裁剪）都必须按 alpha 比例参与，不许二值化。
 */

import type { Rect } from "./layerPixels";
import { rectContains, rectEmpty, unionRect } from "./layerPixels";

/** 逐像素选区掩码（画布坐标）。 */
export interface SelectionMask {
  w: number;
  h: number;
  /** 行主序，长度 = w*h，每像素 0..255。 */
  data: Uint8Array;
}

/** 编辑器选区：矩形（框选/全选）或掩码（魔棒）。两者互斥，新选区替换旧的。 */
export type EditorSelection =
  | { kind: "rect"; rect: Rect }
  | { kind: "mask"; mask: SelectionMask };

export function makeMask(w: number, h: number): SelectionMask {
  return { w: Math.max(1, Math.round(w)), h: Math.max(1, Math.round(h)), data: new Uint8Array(Math.max(1, Math.round(w)) * Math.max(1, Math.round(h))) };
}

/** 掩码取值；越界 = 0（不选）。 */
export function maskAt(m: SelectionMask, x: number, y: number): number {
  const ix = Math.floor(x);
  const iy = Math.floor(y);
  if (ix < 0 || iy < 0 || ix >= m.w || iy >= m.h) return 0;
  return m.data[iy * m.w + ix];
}

/** 掩码的非零外接矩形；全空 = null。结果按掩码身份缓存（掩码不可变，每次组合都新建）。 */
const boundsCache = new WeakMap<SelectionMask, Rect | null>();

export function maskBoundsOf(m: SelectionMask): Rect | null {
  const hit = boundsCache.get(m);
  if (hit !== undefined) return hit;
  let x0 = m.w;
  let y0 = m.h;
  let x1 = -1;
  let y1 = -1;
  for (let y = 0; y < m.h; y += 1) {
    const row = y * m.w;
    for (let x = 0; x < m.w; x += 1) {
      if (m.data[row + x] > 0) {
        if (x < x0) x0 = x;
        if (x > x1) x1 = x;
        if (y < y0) y0 = y;
        if (y > y1) y1 = y;
      }
    }
  }
  const result = x1 < 0 ? null : { x: x0, y: y0, w: x1 - x0 + 1, h: y1 - y0 + 1 };
  boundsCache.set(m, result);
  return result;
}

/** 矩形 → 全选掩码（画布尺寸内）。 */
export function rectToMask(rect: Rect, canvasW: number, canvasH: number): SelectionMask {
  const m = makeMask(canvasW, canvasH);
  const x0 = Math.max(0, Math.round(rect.x));
  const y0 = Math.max(0, Math.round(rect.y));
  const x1 = Math.min(canvasW, Math.round(rect.x + rect.w));
  const y1 = Math.min(canvasH, Math.round(rect.y + rect.h));
  for (let y = y0; y < y1; y += 1) {
    m.data.fill(255, y * m.w + x0, y * m.w + x1);
  }
  return m;
}

/**
 * 多边形（顶点列，画布坐标）→ 掩码选区。**偶奇填充**：扫描线逐行求交点、两两配对为内部段。
 *
 * 两种边缘口径（调用方按工具模式选）：
 * - **硬切**（aa 缺省 false）：二值 255/0，像素中心落在段内才选中——像素图安全，边缘无半透明。
 * - **柔化**（aa = true）：每像素 4×4 子采样算覆盖率，边缘像素给中间 alpha（羽化边）。
 *   下游拷贝/删除/落墨本就按 alpha 比例参与，半透明选区天然成立。
 *
 * 顶点允许出画布（掩码天然裁剪）；只扫多边形外接框内的行（4K 图整幅扫是纯烧）。
 * 少于 3 个顶点 = 空掩码。
 */
export function polygonToMask(
  pts: readonly { x: number; y: number }[],
  canvasW: number,
  canvasH: number,
  opts?: { aa?: boolean }
): SelectionMask {
  const m = makeMask(canvasW, canvasH);
  if (pts.length < 3) return m;
  const aa = opts?.aa ?? false;
  // 外接框（夹进画布）：只扫框内的行/列
  let bx0 = Infinity, by0 = Infinity, bx1 = -Infinity, by1 = -Infinity;
  for (const p of pts) {
    if (p.x < bx0) bx0 = p.x;
    if (p.x > bx1) bx1 = p.x;
    if (p.y < by0) by0 = p.y;
    if (p.y > by1) by1 = p.y;
  }
  const y0 = Math.max(0, Math.floor(by0));
  const y1 = Math.min(canvasH - 1, Math.ceil(by1));
  const x0 = Math.max(0, Math.floor(bx0));
  const x1 = Math.min(canvasW - 1, Math.ceil(bx1));
  const n = pts.length;
  /** 点是否在多边形内（射线，偶奇）。柔化模式的子采样用。 */
  const inside = (px: number, py: number): boolean => {
    let hit = false;
    for (let i = 0, j = n - 1; i < n; j = i++) {
      const a = pts[i];
      const b = pts[j];
      if (a.y > py !== b.y > py && px < ((b.x - a.x) * (py - a.y)) / (b.y - a.y) + a.x) hit = !hit;
    }
    return hit;
  };
  for (let y = y0; y <= y1; y += 1) {
    const row = y * m.w;
    if (!aa) {
      const cy = y + 0.5;
      const xs: number[] = [];
      for (let i = 0; i < n; i += 1) {
        const a = pts[i];
        const b = pts[(i + 1) % n];
        if ((a.y <= cy && b.y > cy) || (b.y <= cy && a.y > cy)) {
          xs.push(a.x + ((cy - a.y) / (b.y - a.y)) * (b.x - a.x));
        }
      }
      if (xs.length < 2) continue;
      xs.sort((p, q) => p - q);
      for (let k = 0; k + 1 < xs.length; k += 2) {
        for (let x = Math.max(x0, Math.floor(xs[k])); x <= x1 && x <= Math.ceil(xs[k + 1]); x += 1) {
          const cx = x + 0.5;
          if (cx >= xs[k] && cx < xs[k + 1]) m.data[row + x] = 255;
        }
      }
    } else {
      // 4×4 子采样：子样中心 (x + (i+0.5)/4, y + (j+0.5)/4)，覆盖率 → alpha
      for (let x = x0; x <= x1; x += 1) {
        let hitCount = 0;
        for (let sy = 0; sy < 4; sy += 1) {
          const py = y + (sy + 0.5) / 4;
          for (let sx = 0; sx < 4; sx += 1) {
            if (inside(x + (sx + 0.5) / 4, py)) hitCount += 1;
          }
        }
        if (hitCount > 0) m.data[row + x] = Math.round((255 * hitCount) / 16);
      }
    }
  }
  return m;
}


/**
 * 椭圆（内切于 rect，画布坐标）→ 掩码选区。
 * 硬切（aa 缺省 false）：像素中心落在椭圆内才选中，二值 255/0。
 * 柔化（aa = true）：每像素 4×4 子采样算覆盖率，边缘像素给中间 alpha。
 * rect 可以超出画布（掩码天然裁剪）；宽或高小于 1 = 空掩码。只扫 rect 与画布相交的行列。
 */
export function ellipseToMask(rect: Rect, canvasW: number, canvasH: number, opts?: { aa?: boolean }): SelectionMask {
  const m = makeMask(canvasW, canvasH);
  if (rect.w < 1 || rect.h < 1) return m;
  const aa = opts?.aa ?? false;
  const cx = rect.x + rect.w / 2;
  const cy = rect.y + rect.h / 2;
  const rx = rect.w / 2;
  const ry = rect.h / 2;
  const inside = (px: number, py: number): boolean => ((px - cx) / rx) ** 2 + ((py - cy) / ry) ** 2 <= 1;
  // 只扫 rect 与画布相交的行列（右/下界为开区间）
  const x0 = Math.max(0, Math.floor(rect.x));
  const y0 = Math.max(0, Math.floor(rect.y));
  const x1 = Math.min(canvasW, Math.ceil(rect.x + rect.w));
  const y1 = Math.min(canvasH, Math.ceil(rect.y + rect.h));
  for (let y = y0; y < y1; y += 1) {
    const row = y * m.w;
    for (let x = x0; x < x1; x += 1) {
      if (!aa) {
        if (inside(x + 0.5, y + 0.5)) m.data[row + x] = 255;
      } else {
        // 4×4 子采样：子样中心 (x + (i+0.5)/4, y + (j+0.5)/4)，覆盖率 → alpha（与 polygonToMask 柔化同口径）
        let hitCount = 0;
        for (let sy = 0; sy < 4; sy += 1) {
          const py = y + (sy + 0.5) / 4;
          for (let sx = 0; sx < 4; sx += 1) {
            if (inside(x + (sx + 0.5) / 4, py)) hitCount += 1;
          }
        }
        if (hitCount > 0) m.data[row + x] = Math.round((255 * hitCount) / 16);
      }
    }
  }
  return m;
}

/** 并集（加选）：逐像素取较大者。 */
export function maskUnion(a: SelectionMask, b: SelectionMask): SelectionMask {
  const out = makeMask(a.w, a.h);
  for (let i = 0; i < out.data.length; i += 1) {
    out.data[i] = Math.max(a.data[i] ?? 0, b.data[i] ?? 0);
  }
  return out;
}

/** 交集（交叉选）：逐像素取较小者。 */
export function maskIntersect(a: SelectionMask, b: SelectionMask): SelectionMask {
  const out = makeMask(a.w, a.h);
  for (let i = 0; i < out.data.length; i += 1) {
    out.data[i] = Math.min(a.data[i] ?? 0, b.data[i] ?? 0);
  }
  return out;
}

/** 差集（减选）：a 减去 b，逐像素 a·(1 - b/255)。 */
export function maskSubtract(a: SelectionMask, b: SelectionMask): SelectionMask {
  const out = makeMask(a.w, a.h);
  for (let i = 0; i < out.data.length; i += 1) {
    out.data[i] = Math.round(a.data[i] * (1 - (b.data[i] ?? 0) / 255));
  }
  return out;
}

/** 掩码边界像素缓存（掩码不可变）：蚂蚁线每 60ms 一帧，逐帧重扫 4K 图就是每帧 1600 万次。 */
const boundaryCache = new WeakMap<SelectionMask, { x: number; y: number }[]>();

/** 掩码边界像素（m>0 且任一 4 邻为 0 或出界）；按掩码身份缓存，蚂蚁线动画复用。 */
export function maskBoundary(m: SelectionMask): { x: number; y: number }[] {
  const hit = boundaryCache.get(m);
  if (hit) return hit;
  const at = (x: number, y: number) => (x < 0 || y < 0 || x >= m.w || y >= m.h ? 0 : m.data[y * m.w + x]);
  const out: { x: number; y: number }[] = [];
  for (let y = 0; y < m.h; y += 1) {
    const row = y * m.w;
    for (let x = 0; x < m.w; x += 1) {
      if (m.data[row + x] === 0) continue;
      if (at(x - 1, y) === 0 || at(x + 1, y) === 0 || at(x, y - 1) === 0 || at(x, y + 1) === 0) {
        out.push({ x, y });
      }
    }
  }
  boundaryCache.set(m, out);
  return out;
}

/** 选区是否命中某点（矩形：点在内；掩码：该点 alpha>0）。 */
export function selectionContains(sel: EditorSelection | null, x: number, y: number): boolean {
  if (!sel) return false;
  if (sel.kind === "rect") return !rectEmpty(sel.rect) && rectContains(sel.rect, x, y);
  return maskAt(sel.mask, x, y) > 0;
}

/** 选区外接矩形（掩码取非零外接；null 选区 = null）。 */
export function selectionBoundsOf(sel: EditorSelection | null): Rect | null {
  if (!sel) return null;
  if (sel.kind === "rect") return rectEmpty(sel.rect) ? null : sel.rect;
  return maskBoundsOf(sel.mask);
}

/** 组合操作：替换 / 加选 / 减选 / 交叉选。 */
export type SelectionOp = "replace" | "add" | "subtract" | "intersect";

/**
 * 加选/减选的统一入口：base（可空）与 patch（矩形或掩码）按 op 组合，产出新选区。
 * - replace：patch 原样（矩形保持矩形，不升掩码）。
 * - add / subtract / intersect：统一升到掩码域运算（画布尺寸取两者最大）。
 *   intersect 的 base 为空时交集为空掩码。
 * 结果即使一个像素都不剩也返回全空掩码（不返回 null），判空归调用方。
 */
export function combineSelection(
  base: EditorSelection | null,
  patch: EditorSelection,
  op: SelectionOp,
  canvasW: number,
  canvasH: number
): EditorSelection {
  if (op === "replace") return patch;
  const toMask = (s: EditorSelection): SelectionMask =>
    s.kind === "mask" ? s.mask : rectToMask(s.rect, canvasW, canvasH);
  const a = base ? toMask(base) : makeMask(canvasW, canvasH);
  const b = toMask(patch);
  const mask = op === "add" ? maskUnion(a, b) : op === "subtract" ? maskSubtract(a, b) : maskIntersect(a, b);
  return { kind: "mask", mask };
}

/**
 * 反选：画布范围内，原来选中的变不选、不选的变选中（半透明选中率取 255 - 原值）。
 * 无选区 = null（反选没有对象）；反选后一个像素都不剩（原来是全选）= null。
 */
export function invertSelection(sel: EditorSelection | null, canvasW: number, canvasH: number): EditorSelection | null {
  if (!sel) return null;
  const src = sel.kind === "mask" ? sel.mask : rectToMask(sel.rect, canvasW, canvasH);
  const out = makeMask(canvasW, canvasH);
  let any = false;
  for (let y = 0; y < out.h; y += 1) {
    for (let x = 0; x < out.w; x += 1) {
      const v = 255 - maskAt(src, x, y);
      out.data[y * out.w + x] = v;
      if (v > 0) any = true;
    }
  }
  return any ? { kind: "mask", mask: out } : null;
}

/** 掩码里与另一选区重合区域的最大 alpha（命中辅助；矩形选区用 rectContains 就够，不走这里）。 */
export function maskOverlapsRect(m: SelectionMask, r: Rect): boolean {
  const x0 = Math.max(0, Math.floor(r.x));
  const y0 = Math.max(0, Math.floor(r.y));
  const x1 = Math.min(m.w, Math.ceil(r.x + r.w));
  const y1 = Math.min(m.h, Math.ceil(r.y + r.h));
  for (let y = y0; y < y1; y += 1) {
    for (let x = x0; x < x1; x += 1) {
      if (m.data[y * m.w + x] > 0) return true;
    }
  }
  return false;
}

/**
 * 稀疏化折线：从第一个点起，只保留与上一个保留点距离 >= minDist 的点；最后一个点总是保留。
 * 不改入参；点数 <= 2 原样返回一份拷贝。
 */
export function simplifyPath(pts: readonly { x: number; y: number }[], minDist: number): { x: number; y: number }[] {
  if (pts.length <= 2) return pts.map((p) => ({ x: p.x, y: p.y }));
  const out: { x: number; y: number }[] = [{ x: pts[0].x, y: pts[0].y }];
  let last = pts[0];
  for (let i = 1; i < pts.length - 1; i += 1) {
    const p = pts[i];
    if (Math.hypot(p.x - last.x, p.y - last.y) >= minDist) {
      out.push({ x: p.x, y: p.y });
      last = p;
    }
  }
  const end = pts[pts.length - 1];
  out.push({ x: end.x, y: end.y });
  return out;
}

// re-export 便于调用方一处 import
export { unionRect };
