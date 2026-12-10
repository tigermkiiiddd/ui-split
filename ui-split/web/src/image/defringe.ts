/**
 * 边缘颜色去污染（defringe）——抠图管线 ImageBuffer.Defringe 的编辑器同款移植。
 *
 * 背景：魔棒删掉底色后，抗锯齿边缘的半透明像素 RGB 里还混着旧底色，显示为
 * 一圈底色镶边（染色）。修法与抠图管线一致：只对**半透明边缘像素**（5 < α < 250）
 * 重着色——沿 8 个方向各找**最近的不透明主体像素**（α ≥ 250，直线最多 6 步），
 * 取均值写回 RGB；alpha 一律不动（形状/软边保持原样）。
 *
 * 只重着色、不动 alpha 是口径：染色是颜色问题不是形状问题；把边缘一律弄实会
 * 毁掉作品里有意的半透明（光晕/烟雾），所以作用域由调用方用 band 圈定
 * （编辑器里 = 刚被删的选区外扩 2px 的边缘带），带外像素一律不碰。
 */

/** 去污染作用带：选区外扩多少缓冲像素（用户定稿 1px：2px 会啃到不该动的边缘细节）。 */
export const DEFRINGE_BAND_PX = 1;

/** 不透明判定阈值 / 半透明判定区间，与后端 Defringe 同数。 */
const OPAQUE_MIN = 250;
const TRANSPARENT_MAX = 5;
/** 每个方向直线搜索的最大步数，与后端同数。 */
const MAX_STEPS = 6;

const DIRS: ReadonlyArray<readonly [number, number]> = [
  [1, 0], [-1, 0], [0, 1], [0, -1],
  [1, 1], [1, -1], [-1, 1], [-1, -1],
];

/**
 * 对 band 标记的像素做去污染重着色（就地写回 data）。
 *
 * @param data 整幅缓冲的 RGBA（删除已生效的版本——被删像素 α=0，不会被当成主体色）
 * @param w/h 整幅缓冲尺寸
 * @param band rect 局部布尔网格（rect.w×rect.h，1 = 该像素要处理）
 * @param rect band 网格对应的缓冲区域
 */
export function defringeBand(
  data: Uint8ClampedArray,
  w: number,
  h: number,
  band: Uint8Array,
  rect: { x: number; y: number; w: number; h: number }
): void {
  for (let by = 0; by < rect.h; by += 1) {
    for (let bx = 0; bx < rect.w; bx += 1) {
      if (!band[by * rect.w + bx]) continue;
      const gx = rect.x + bx;
      const gy = rect.y + by;
      const gi = (gy * w + gx) * 4;
      const a = data[gi + 3];
      if (a <= TRANSPARENT_MAX || a >= OPAQUE_MIN) continue;

      let r = 0, g = 0, b = 0, n = 0;
      for (const [dx, dy] of DIRS) {
        let cx = gx;
        let cy = gy;
        for (let step = 0; step < MAX_STEPS; step += 1) {
          cx += dx;
          cy += dy;
          if (cx < 0 || cy < 0 || cx >= w || cy >= h) break;
          const ci = (cy * w + cx) * 4;
          if (data[ci + 3] < OPAQUE_MIN) continue;
          r += data[ci];
          g += data[ci + 1];
          b += data[ci + 2];
          n += 1;
          break;
        }
      }
      // 找不到任何不透明主体（周围全被删空）= 保持原色，不瞎猜
      if (n === 0) continue;
      data[gi] = r / n;
      data[gi + 1] = g / n;
      data[gi + 2] = b / n;
    }
  }
}

/**
 * 由"缓冲选中标记"算**外扩圈**：选区外、贴着选区的那一圈（Chebyshev ≤ radius，**不含
 * 选中像素本身**）。用户定稿：魔棒删除看着是一个选区，内部是两套逻辑——核心选区按
 * 原版逻辑实删，这一圈单独特殊处理（半透明 + 去污染）；去污染也只碰这一圈。
 * rect 局部坐标（与 defringeBand 同参）；sel 由调用方按选中率 > 0 逐像素填好。
 */
export function defringeBandGrid(sel: Uint8Array, rect: { w: number; h: number }, radius = DEFRINGE_BAND_PX): Uint8Array {
  const band = new Uint8Array(sel.length);
  for (let by = 0; by < rect.h; by += 1) {
    for (let bx = 0; bx < rect.w; bx += 1) {
      if (sel[by * rect.w + bx]) continue;
      let near = false;
      for (let dy = -radius; dy <= radius && !near; dy += 1) {
        const yy = by + dy;
        if (yy < 0 || yy >= rect.h) continue;
        for (let dx = -radius; dx <= radius; dx += 1) {
          const xx = bx + dx;
          if (xx < 0 || xx >= rect.w) continue;
          if (sel[yy * rect.w + xx]) {
            near = true;
            break;
          }
        }
      }
      if (near) band[by * rect.w + bx] = 1;
    }
  }
  return band;
}

/**
 * 外扩圈的**半透明化**（用户定稿：圈 = 独立选区逻辑，强行压成半透明）：
 * 按这个像素里掺了多少背景色压 alpha——解混口径：像素 P 在 背景色 B ↔ 邻近前景色 F
 * 的连线上占的前景比例 t = |P−B| / |F−B|（RGB Chebyshev，钳到 0..1），alpha ×= t。
 * 越贴背景越透明，纯前景（t≥1）不动。F 沿 8 方向找最近不透明像素（α≥250，≤6 步），
 * 找不到（周围全空）保持原样不瞎猜；B = 被删背景的众数色（调用方给）。
 */
export function featherRingAlpha(
  data: Uint8ClampedArray,
  w: number,
  h: number,
  ring: Uint8Array,
  rect: { x: number; y: number; w: number; h: number },
  bg: { r: number; g: number; b: number }
): void {
  for (let by = 0; by < rect.h; by += 1) {
    for (let bx = 0; bx < rect.w; bx += 1) {
      if (!ring[by * rect.w + bx]) continue;
      const gx = rect.x + bx;
      const gy = rect.y + by;
      const gi = (gy * w + gx) * 4;
      const a = data[gi + 3];
      if (a === 0) continue;

      let r = 0, g = 0, b = 0, n = 0;
      for (const [dx, dy] of DIRS) {
        let cx = gx;
        let cy = gy;
        for (let step = 0; step < MAX_STEPS; step += 1) {
          cx += dx;
          cy += dy;
          if (cx < 0 || cy < 0 || cx >= w || cy >= h) break;
          const ci = (cy * w + cx) * 4;
          if (data[ci + 3] < OPAQUE_MIN) continue;
          r += data[ci];
          g += data[ci + 1];
          b += data[ci + 2];
          n += 1;
          break;
        }
      }
      if (n === 0) continue;
      const fr = r / n;
      const fg = g / n;
      const fb = b / n;
      const dF = Math.max(Math.abs(fr - bg.r), Math.abs(fg - bg.g), Math.abs(fb - bg.b));
      if (dF <= 0) continue; // 前景色与背景色相同：解混无意义，保持原样
      const pr = data[gi];
      const pg = data[gi + 1];
      const pb = data[gi + 2];
      const dP = Math.max(Math.abs(pr - bg.r), Math.abs(pg - bg.g), Math.abs(pb - bg.b));
      const t = Math.min(1, dP / dF);
      data[gi + 3] = Math.round(a * t);
    }
  }
}
