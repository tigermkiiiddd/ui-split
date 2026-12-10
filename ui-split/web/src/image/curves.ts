/**
 * 曲线调整（RGB 主曲线）的纯数学：控制点 → 256 项 LUT → 逐像素应用。
 *
 * 口径：
 * - **控制点是 0..1 的单调点列**（x 升序、y 任意但插值保证单调不减），存进 LayerDoc
 *   （`EditorLayer.curvePoints`），随文档快照往返——曲线层没有像素缓冲，参数就是它的一切。
 * - **插值用单调三次样条（Fritsch-Carlson）**：普通 Catmull-Rom 在陡峭点会过冲出
 *   [0,1] 范围（表现为"拉个 S 曲线高光反而发灰/出负值"），单调样条保证 LUT 单调不减、
 *   端点钳制，输出永远合法。
 * - **LUT 是 256 项 Uint8Array**：应用就是 `lut[v]` 查表，RGB 三通道同一张（主曲线）。
 */

/** 曲线控制点（0..1；x 必须升序）。 */
export interface CurvePoint {
  x: number;
  y: number;
}

/** 恒等曲线：两点 (0,0)-(1,1)。 */
export function identityCurvePoints(): CurvePoint[] {
  return [
    { x: 0, y: 0 },
    { x: 1, y: 1 },
  ];
}

const clamp01 = (v: number): number => (v < 0 ? 0 : v > 1 ? 1 : v);

/** 清洗控制点：钳进 0..1、按 x 升序、去掉 x 重复（留 y 平均）、至少两点。 */
export function sanitizeCurvePoints(points: readonly CurvePoint[]): CurvePoint[] {
  const sorted = points
    .map((p) => ({ x: clamp01(Number(p.x) || 0), y: clamp01(Number(p.y) || 0) }))
    .sort((a, b) => a.x - b.x);
  const deduped: CurvePoint[] = [];
  for (const p of sorted) {
    const last = deduped[deduped.length - 1];
    if (last && Math.abs(p.x - last.x) < 1e-6) {
      last.y = clamp01((last.y + p.y) / 2);
    } else {
      deduped.push({ x: p.x, y: p.y });
    }
  }
  if (deduped.length < 2) return identityCurvePoints();
  return deduped;
}

/**
 * 控制点 → 256 项 LUT（索引 = 输入 0..255，值 = 输出 0..255，单调不减）。
 *
 * 分段三次 Hermite：每段斜率由相邻割线斜率的调和平均给出（Fritsch-Carlson 单调约束：
 * 段内任一端点斜率超出割线斜率 3 倍就压回 3 倍），保证段内单调、全局单调不减。
 */
export function buildCurveLut(points: readonly CurvePoint[]): Uint8Array {
  const pts = sanitizeCurvePoints(points);
  const n = pts.length;
  const lut = new Uint8Array(256);

  // 割线斜率
  const dx: number[] = [];
  const dy: number[] = [];
  const m: number[] = [];
  for (let i = 0; i < n - 1; i += 1) {
    dx[i] = pts[i + 1].x - pts[i].x;
    dy[i] = pts[i + 1].y - pts[i].y;
    m[i] = dy[i] / (dx[i] || 1e-9);
  }
  // 端点斜率 = 邻段割线；内点 = 两割线符号一致时取调和平均（否则 0，出拐点）
  const d: number[] = new Array(n).fill(0);
  d[0] = m[0];
  d[n - 1] = m[n - 2];
  for (let i = 1; i < n - 1; i += 1) {
    if (m[i - 1] * m[i] <= 0) {
      d[i] = 0;
    } else {
      const w1 = 2 * dx[i] + dx[i - 1];
      const w2 = dx[i] + 2 * dx[i - 1];
      d[i] = (w1 + w2) / (w1 / m[i - 1] + w2 / m[i]);
    }
  }
  // Fritsch-Carlson 压制：端点斜率不超本段割线 3 倍
  for (let i = 0; i < n - 1; i += 1) {
    const s = dy[i] / (dx[i] || 1e-9);
    if (s === 0) {
      d[i] = 0;
      d[i + 1] = 0;
      continue;
    }
    const a = d[i] / s;
    const b = d[i + 1] / s;
    if (a > 3) d[i] = 3 * s;
    if (b > 3) d[i + 1] = 3 * s;
  }

  // 逐段填充 LUT（x 域 0..1 均匀采样映射到 0..255）
  for (let v = 0; v < 256; v += 1) {
    const x = v / 255;
    let seg = n - 2;
    for (let i = 0; i < n - 1; i += 1) {
      if (x <= pts[i + 1].x) {
        seg = i;
        break;
      }
    }
    const h = dx[seg] || 1e-9;
    const t = Math.min(1, Math.max(0, (x - pts[seg].x) / h));
    const t2 = t * t;
    const t3 = t2 * t;
    const h00 = 2 * t3 - 3 * t2 + 1;
    const h10 = t3 - 2 * t2 + t;
    const h01 = -2 * t3 + 3 * t2;
    const h11 = t3 - t2;
    const y = h00 * pts[seg].y + h10 * h * d[seg] + h01 * pts[seg + 1].y + h11 * h * d[seg + 1];
    lut[v] = Math.round(clamp01(y) * 255);
  }
  // 单调不减兜底（插值数值误差可能产生 1 级回退）
  for (let v = 1; v < 256; v += 1) {
    if (lut[v] < lut[v - 1]) lut[v] = lut[v - 1];
  }
  return lut;
}

/** LUT 是否恒等（全段 lut[v]===v）：恒等曲线层合成时直接跳过，省一次整幅快照。 */
export function isIdentityLut(lut: Uint8Array): boolean {
  for (let v = 0; v < 256; v += 1) {
    if (lut[v] !== v) return false;
  }
  return true;
}

/** 曲线的可视化采样（编辑器画曲线用，256 点足够平滑）。 */
export function sampleCurveY(points: readonly CurvePoint[], x01: number): number {
  const lut = buildCurveLut(points);
  return lut[Math.min(255, Math.max(0, Math.round(x01 * 255)))] / 255;
}

/** 把 LUT 应用到一块 ImageData（RGB 三通道，alpha 不动）。 */
export function applyCurveToImageData(img: { data: Uint8ClampedArray }, lut: Uint8Array): void {
  const d = img.data;
  for (let i = 0; i < d.length; i += 4) {
    d[i] = lut[d[i]];
    d[i + 1] = lut[d[i + 1]];
    d[i + 2] = lut[d[i + 2]];
  }
}
