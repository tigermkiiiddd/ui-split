import { describe, expect, it } from "vitest";
import {
  combineSelection,
  ellipseToMask,
  makeMask,
  maskAt,
  maskBoundsOf,
  maskBoundary,
  invertSelection,
  polygonToMask,
  maskIntersect,
  maskSubtract,
  maskUnion,
  rectToMask,
  selectionBoundsOf,
  selectionContains,
  simplifyPath,
  type EditorSelection,
} from "./selection";

/**
 * 选区模型的回归：掩码是逐像素 alpha（0..255），所有组合/命中/边界都必须按比例，
 * 二值化任何一步都会把"半透明软边选区"偷偷变成硬边。
 */

describe("maskAt / maskBoundsOf / maskBoundary", () => {
  it("越界取 0；外接矩形只包非零区", () => {
    const m = makeMask(10, 8);
    m.data[3 * 10 + 4] = 255; // (4,3)
    m.data[3 * 10 + 6] = 128; // (6,3)
    expect(maskAt(m, 4, 3)).toBe(255);
    expect(maskAt(m, 5, 3)).toBe(0);
    expect(maskAt(m, -1, 3)).toBe(0);
    expect(maskAt(m, 99, 99)).toBe(0);
    expect(maskBoundsOf(m)).toEqual({ x: 4, y: 3, w: 3, h: 1 });
  });

  it("全空掩码外接 = null", () => {
    expect(maskBoundsOf(makeMask(5, 5))).toBeNull();
  });

  it("边界 = m>0 且任一 4 邻为 0/出界", () => {
    const m = makeMask(3, 3);
    for (let y = 0; y < 3; y += 1) for (let x = 0; x < 3; x += 1) m.data[y * 3 + x] = 255;
    m.data[1 * 3 + 1] = 0; // 中心挖空
    const b = maskBoundary(m);
    // 3×3 实心挖中心：全部 8 个外圈像素都是边界，中心不是
    expect(b).toHaveLength(8);
    expect(b.some((p) => p.x === 1 && p.y === 1)).toBe(false);
  });
});

describe("rectToMask / maskUnion / maskSubtract", () => {
  it("矩形转掩码，越界裁进画布", () => {
    const m = rectToMask({ x: -5, y: -5, w: 10, h: 10 }, 8, 8);
    expect(maskBoundsOf(m)).toEqual({ x: 0, y: 0, w: 5, h: 5 });
  });

  it("并集取较大者（硬边并硬边）", () => {
    const a = rectToMask({ x: 0, y: 0, w: 4, h: 4 }, 8, 8);
    const b = rectToMask({ x: 2, y: 2, w: 4, h: 4 }, 8, 8);
    const u = maskUnion(a, b);
    expect(maskAt(u, 1, 1)).toBe(255);
    expect(maskAt(u, 5, 5)).toBe(255);
    expect(maskAt(u, 7, 7)).toBe(0);
  });

  it("减选按 alpha 比例：软边被半选掩码压到半透明，不是清零", () => {
    const a = makeMask(4, 1);
    a.data[0] = 255;
    a.data[1] = 255;
    a.data[2] = 128;
    const b = makeMask(4, 1);
    b.data[1] = 255; // 全选处减干净
    b.data[2] = 128; // 半选处减一半
    const s = maskSubtract(a, b);
    expect(s.data[0]).toBe(255);
    expect(s.data[1]).toBe(0);
    expect(s.data[2]).toBe(64); // 128 × (1 - 128/255) ≈ 64
  });
});

describe("selectionContains / selectionBoundsOf / combineSelection", () => {
  const rectSel: EditorSelection = { kind: "rect", rect: { x: 1, y: 1, w: 4, h: 4 } };

  it("矩形命中按点；掩码命中按 alpha", () => {
    const m = makeMask(8, 8);
    m.data[2 * 8 + 6] = 200;
    const maskSel: EditorSelection = { kind: "mask", mask: m };
    expect(selectionContains(rectSel, 1, 1)).toBe(true);
    expect(selectionContains(rectSel, 0, 0)).toBe(false);
    expect(selectionContains(maskSel, 6, 2)).toBe(true);
    expect(selectionContains(maskSel, 0, 0)).toBe(false);
    expect(selectionContains(null, 1, 1)).toBe(false);
  });

  it("掩码外接 = 选区外接", () => {
    const m = makeMask(8, 8);
    m.data[5 * 8 + 3] = 255;
    expect(selectionBoundsOf({ kind: "mask", mask: m })).toEqual({ x: 3, y: 5, w: 1, h: 1 });
    expect(selectionBoundsOf(null)).toBeNull();
  });

  it("combine：replace 保持矩形不升掩码；add/subtract 升掩码域", () => {
    const patch: EditorSelection = { kind: "rect", rect: { x: 2, y: 2, w: 2, h: 2 } };
    const replaced = combineSelection(rectSel, patch, "replace", 8, 8);
    expect(replaced.kind).toBe("rect");

    const added = combineSelection(rectSel, patch, "add", 8, 8);
    expect(added.kind).toBe("mask");
    if (added.kind === "mask") {
      expect(maskAt(added.mask, 1, 1)).toBe(255);
      expect(maskAt(added.mask, 3, 3)).toBe(255);
    }

    const subtracted = combineSelection(rectSel, { kind: "rect", rect: { x: 1, y: 1, w: 2, h: 2 } }, "subtract", 8, 8);
    expect(subtracted.kind).toBe("mask");
    if (subtracted.kind === "mask") {
      expect(maskAt(subtracted.mask, 1, 1)).toBe(0);
      expect(maskAt(subtracted.mask, 4, 4)).toBe(255);
    }

    // base 为空的加选 = patch 掩码
    const fromEmpty = combineSelection(null, patch, "add", 8, 8);
    expect(fromEmpty.kind).toBe("mask");
    if (fromEmpty.kind === "mask") expect(maskAt(fromEmpty.mask, 2, 2)).toBe(255);
  });
});

describe("polygonToMask：多边形 → 掩码（偶奇填充）", () => {
  it("轴对齐正方形：内部全选、外部不选", () => {
    const m = polygonToMask(
      [
        { x: 1, y: 1 },
        { x: 4, y: 1 },
        { x: 4, y: 4 },
        { x: 1, y: 4 },
      ],
      8,
      8
    );
    // 像素中心在 [1,4)x[1,4) 内的才选中
    expect(maskAt(m, 1, 1)).toBe(255);
    expect(maskAt(m, 3, 3)).toBe(255);
    expect(maskAt(m, 4, 4)).toBe(0);
    expect(maskAt(m, 0, 0)).toBe(0);
    expect(maskAt(m, 5, 2)).toBe(0);
  });

  it("三角形：斜边按中心判定（右下角不在内）", () => {
    const m = polygonToMask(
      [
        { x: 0, y: 0 },
        { x: 4, y: 0 },
        { x: 0, y: 4 },
      ],
      8,
      8
    );
    expect(maskAt(m, 0, 0)).toBe(255);
    // 中心 (3.5,3.5) 在斜边 x+y=4 外
    expect(maskAt(m, 3, 3)).toBe(0);
    // 中心 (1.5,1.5) 在内
    expect(maskAt(m, 1, 1)).toBe(255);
  });

  it("出画布顶点被裁剪；不足 3 点 = 空掩码", () => {
    const m = polygonToMask(
      [
        { x: -4, y: -4 },
        { x: 4, y: -4 },
        { x: 4, y: 4 },
        { x: -4, y: 4 },
      ],
      4,
      4
    );
    expect(maskAt(m, 0, 0)).toBe(255);
    expect(maskAt(m, 3, 3)).toBe(255);
    const empty = polygonToMask([{ x: 0, y: 0 }, { x: 2, y: 2 }], 4, 4);
    expect(maskBoundsOf(empty)).toBeNull();
  });
});

describe("invertSelection：反选", () => {
  it("无选区 → null", () => {
    expect(invertSelection(null, 10, 10)).toBeNull();
  });

  it("矩形反选：选中的变不选、不选的变选中", () => {
    const sel: EditorSelection = { kind: "rect", rect: { x: 0, y: 0, w: 5, h: 10 } };
    const inv = invertSelection(sel, 10, 10);
    expect(inv?.kind).toBe("mask");
    if (inv?.kind !== "mask") return;
    expect(inv.mask.w).toBe(10);
    expect(inv.mask.h).toBe(10);
    for (let y = 0; y < 10; y += 1) {
      for (let x = 0; x < 10; x += 1) {
        expect(maskAt(inv.mask, x, y)).toBe(x < 5 ? 0 : 255);
      }
    }
  });

  it("全选矩形反选后一个像素都不剩 → null", () => {
    const sel: EditorSelection = { kind: "rect", rect: { x: 0, y: 0, w: 10, h: 10 } };
    expect(invertSelection(sel, 10, 10)).toBeNull();
  });

  it("半透明掩码取 255 - 原值：100 → 155", () => {
    const m = makeMask(4, 4);
    m.data[1 * 4 + 1] = 100;
    const inv = invertSelection({ kind: "mask", mask: m }, 4, 4);
    expect(inv?.kind).toBe("mask");
    if (inv?.kind === "mask") expect(maskAt(inv.mask, 1, 1)).toBe(155);
  });

  it("反选两次 = 原选区（矩形先转掩码比对）", () => {
    const rect = { x: 2, y: 1, w: 4, h: 3 };
    const sel: EditorSelection = { kind: "rect", rect };
    const once = invertSelection(sel, 10, 8);
    const twice = invertSelection(once, 10, 8);
    expect(twice?.kind).toBe("mask");
    if (twice?.kind === "mask") {
      expect(Array.from(twice.mask.data)).toEqual(Array.from(rectToMask(rect, 10, 8).data));
    }
  });

  it("不修改传入的掩码数据", () => {
    const m = makeMask(4, 4);
    m.data[5] = 100;
    const before = Array.from(m.data);
    invertSelection({ kind: "mask", mask: m }, 4, 4);
    expect(Array.from(m.data)).toEqual(before);
  });

  it("矩形超出画布边界的部分不影响结果（只算画布内）", () => {
    const sel: EditorSelection = { kind: "rect", rect: { x: 5, y: -3, w: 20, h: 6 } };
    const inv = invertSelection(sel, 10, 10);
    expect(inv?.kind).toBe("mask");
    if (inv?.kind !== "mask") return;
    expect(inv.mask.w).toBe(10);
    expect(inv.mask.h).toBe(10);
    expect(maskAt(inv.mask, 4, 0)).toBe(255);
    expect(maskAt(inv.mask, 5, 0)).toBe(0);
    expect(maskAt(inv.mask, 5, 2)).toBe(0);
    expect(maskAt(inv.mask, 5, 3)).toBe(255);
  });
});

describe("maskIntersect：交集（交叉选）", () => {
  it("两块部分重叠的矩形 → 只有重叠区为 255", () => {
    const a = rectToMask({ x: 0, y: 0, w: 4, h: 4 }, 8, 8);
    const b = rectToMask({ x: 2, y: 2, w: 4, h: 4 }, 8, 8);
    const r = maskIntersect(a, b);
    expect(maskAt(r, 2, 2)).toBe(255);
    expect(maskAt(r, 3, 3)).toBe(255);
    expect(maskAt(r, 1, 1)).toBe(0);
    expect(maskAt(r, 4, 4)).toBe(0);
    expect(maskBoundsOf(r)).toEqual({ x: 2, y: 2, w: 2, h: 2 });
  });

  it("半透明值取较小者", () => {
    const a = makeMask(3, 1);
    a.data.set([255, 200, 50]);
    const b = makeMask(3, 1);
    b.data.set([128, 255, 255]);
    expect(Array.from(maskIntersect(a, b).data)).toEqual([128, 200, 50]);
  });

  it("不修改传入的掩码数据", () => {
    const a = makeMask(3, 1);
    a.data.set([255, 255, 0]);
    const b = makeMask(3, 1);
    b.data.set([0, 255, 255]);
    const before = [Array.from(a.data), Array.from(b.data)];
    maskIntersect(a, b);
    expect([Array.from(a.data), Array.from(b.data)]).toEqual(before);
  });
});

describe("combineSelection：交叉（intersect）", () => {
  const a: EditorSelection = { kind: "rect", rect: { x: 0, y: 0, w: 5, h: 5 } };
  const b: EditorSelection = { kind: "rect", rect: { x: 3, y: 3, w: 5, h: 5 } };

  it("矩形与矩形交叉 → 掩码，只有交集被选中", () => {
    const r = combineSelection(a, b, "intersect", 10, 10);
    expect(r.kind).toBe("mask");
    if (r.kind !== "mask") return;
    expect(maskAt(r.mask, 3, 3)).toBe(255);
    expect(maskAt(r.mask, 4, 4)).toBe(255);
    expect(maskAt(r.mask, 2, 2)).toBe(0);
    expect(maskAt(r.mask, 5, 5)).toBe(0);
    expect(maskAt(r.mask, 0, 4)).toBe(0);
    expect(maskBoundsOf(r.mask)).toEqual({ x: 3, y: 3, w: 2, h: 2 });
  });

  it("base 为 null → 全空掩码", () => {
    const r = combineSelection(null, b, "intersect", 10, 10);
    expect(r.kind).toBe("mask");
    if (r.kind === "mask") expect(maskBoundsOf(r.mask)).toBeNull();
  });

  it("无交集 → 仍是全空掩码（不是 null）", () => {
    const far: EditorSelection = { kind: "rect", rect: { x: 8, y: 8, w: 2, h: 2 } };
    const r = combineSelection(a, far, "intersect", 10, 10);
    expect(r.kind).toBe("mask");
    if (r.kind === "mask") expect(maskBoundsOf(r.mask)).toBeNull();
  });
});

describe("ellipseToMask：椭圆 → 掩码", () => {
  const full = { x: 0, y: 0, w: 20, h: 20 };

  it("硬切：中心选中、四角不选，左右与上下逐像素镜像对称", () => {
    const m = ellipseToMask(full, 20, 20);
    expect(maskAt(m, 10, 10)).toBe(255);
    for (const [x, y] of [[0, 0], [19, 0], [0, 19], [19, 19]]) expect(maskAt(m, x, y)).toBe(0);
    for (let y = 0; y < 20; y += 1) {
      for (let x = 0; x < 20; x += 1) {
        expect(maskAt(m, x, y)).toBe(maskAt(m, 19 - x, y));
        expect(maskAt(m, x, y)).toBe(maskAt(m, x, 19 - y));
      }
    }
  });

  it("选中像素数接近 π·rx·ry（±5%）", () => {
    const m = ellipseToMask(full, 20, 20);
    let count = 0;
    for (const v of m.data) if (v > 0) count += 1;
    const expected = Math.PI * 10 * 10;
    expect(Math.abs(count - expected) / expected).toBeLessThanOrEqual(0.05);
  });

  it("硬切结果里只有 0 和 255", () => {
    const m = ellipseToMask(full, 20, 20);
    expect(new Set(Array.from(m.data))).toEqual(new Set([0, 255]));
  });

  it("柔化：存在严格介于 0 与 255 之间的边缘像素，中心仍为 255", () => {
    const m = ellipseToMask(full, 20, 20, { aa: true });
    expect(maskAt(m, 10, 10)).toBe(255);
    const soft = Array.from(m.data).filter((v) => v > 0 && v < 255);
    expect(soft.length).toBeGreaterThan(0);
  });

  it("rect 部分超出画布：不抛错，画布内结果与更大画布上裁出的一致", () => {
    const rect = { x: -5, y: -5, w: 20, h: 20 };
    const small = ellipseToMask(rect, 10, 10);
    const big = ellipseToMask(rect, 30, 30);
    expect(small.w).toBe(10);
    expect(small.h).toBe(10);
    for (let y = 0; y < 10; y += 1) {
      for (let x = 0; x < 10; x += 1) {
        expect(maskAt(small, x, y)).toBe(maskAt(big, x, y));
      }
    }
  });

  it("宽或高为 0 → 全空", () => {
    expect(maskBoundsOf(ellipseToMask({ x: 2, y: 2, w: 0, h: 5 }, 10, 10))).toBeNull();
    expect(maskBoundsOf(ellipseToMask({ x: 2, y: 2, w: 5, h: 0 }, 10, 10))).toBeNull();
  });

  it("非正圆：长轴端点内侧选中，短轴同距离处不选中", () => {
    // 中心 (10,10)，rx=10、ry=5；(1,10) 距中心 8.5 < rx；(10,1) 同样距中心 8.5 > ry
    const m = ellipseToMask({ x: 0, y: 5, w: 20, h: 10 }, 20, 20);
    expect(maskAt(m, 1, 10)).toBe(255);
    expect(maskAt(m, 10, 1)).toBe(0);
  });
});

describe("simplifyPath：折线稀疏化", () => {
  it("密集共线点被稀疏到约 长度/minDist 个，首尾保留", () => {
    const pts = Array.from({ length: 201 }, (_, i) => ({ x: i * 0.5, y: 0 }));
    const out = simplifyPath(pts, 10);
    expect(out.length).toBeGreaterThanOrEqual(10);
    expect(out.length).toBeLessThanOrEqual(12);
    expect(out[0]).toEqual(pts[0]);
    expect(out[out.length - 1]).toEqual(pts[200]);
  });

  it("末点即使离上一保留点很近也保留", () => {
    const pts = [{ x: 0, y: 0 }, { x: 1, y: 0 }, { x: 2, y: 0 }, { x: 3, y: 0 }, { x: 3.5, y: 0 }];
    expect(simplifyPath(pts, 2)).toEqual([{ x: 0, y: 0 }, { x: 2, y: 0 }, { x: 3.5, y: 0 }]);
  });

  it("点数 ≤ 2 原样返回一份拷贝", () => {
    const pts = [{ x: 0, y: 0 }, { x: 5, y: 5 }];
    const out = simplifyPath(pts, 3);
    expect(out).toEqual(pts);
    expect(out).not.toBe(pts);
    expect(out[0]).not.toBe(pts[0]);
  });

  it("不修改传入的点数组", () => {
    const pts = [{ x: 0, y: 0 }, { x: 1, y: 0 }, { x: 2, y: 0 }, { x: 3, y: 0 }];
    const before = JSON.stringify(pts);
    simplifyPath(pts, 2.5);
    expect(JSON.stringify(pts)).toBe(before);
  });

  it("minDist 为 0 → 全部保留", () => {
    const pts = [{ x: 0, y: 0 }, { x: 0, y: 0 }, { x: 1, y: 1 }, { x: 1, y: 1 }];
    expect(simplifyPath(pts, 0)).toEqual(pts);
  });
});
