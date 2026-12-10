import { useEffect, useMemo, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { fmt } from "../../i18n/format";
import { useMessages } from "../../i18n/useMessages";
import {
  buildCurveLut,
  identityCurvePoints,
  sanitizeCurvePoints,
  type CurvePoint,
} from "../../image/curves";

/**
 * 曲线编辑器（RGB 主曲线）：可拖控制点的曲线面板，拖动实时预览（父级 applyDoc），
 * 关闭/完成由父级收一条 doc 撤销。
 *
 * 交互（PS 曲线同款简化版）：
 * - 拖控制点改形；点空白处 = 加点；把点拖出面板 = 删该点（端点除外——(0,0)/(1,1) 两端钉死，
 *   拖动只许沿边线走）。
 * - 底衬 = 活动层像素的亮度直方图（可选传入；没有就只画网格）。
 * - 「重置」回恒等曲线；「完成」收尾。
 */
export function CurveEditorModal({
  title,
  points,
  histogram,
  onPreview,
  onDone,
}: {
  title: string;
  points: CurvePoint[];
  /** 活动层像素亮度直方图（256 项）；缺省 = 不画直方图。 */
  histogram?: Uint32Array | null;
  /** 拖动途中的实时预览（父级走 applyDoc，不进撤销栈）。 */
  onPreview: (points: CurvePoint[]) => void;
  /** 完成（收一条 doc 撤销并关闭）。 */
  onDone: () => void;
}) {
  const m = useMessages().layerEditor;
  const [local, setLocal] = useState<CurvePoint[]>(() => sanitizeCurvePoints(points));
  const dragRef = useRef<number | null>(null);
  const canvasRef = useRef<HTMLCanvasElement>(null);

  /** 坐标换算：画布内边距，曲线域 [0,1]² → 面板像素（y 向上）。 */
  const PAD = 24;
  const SIZE = 320;
  const toPx = (p: CurvePoint) => ({ x: PAD + p.x * (SIZE - PAD * 2), y: SIZE - PAD - p.y * (SIZE - PAD * 2) });
  const toCurve = (x: number, y: number) => ({
    x: Math.min(1, Math.max(0, (x - PAD) / (SIZE - PAD * 2))),
    y: Math.min(1, Math.max(0, (SIZE - PAD - y) / (SIZE - PAD * 2))),
  });

  const set = (next: CurvePoint[]) => {
    const clean = sanitizeCurvePoints(next);
    setLocal(clean);
    onPreview(clean);
  };

  const paint = () => {
    const cv = canvasRef.current;
    if (!cv) return;
    const dpr = Math.min(2, window.devicePixelRatio || 1);
    cv.width = SIZE * dpr;
    cv.height = SIZE * dpr;
    const ctx = cv.getContext("2d");
    if (!ctx) return;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, SIZE, SIZE);
    // 面板底 + 网格（4×4）
    ctx.fillStyle = "#14161d";
    ctx.fillRect(PAD, PAD, SIZE - PAD * 2, SIZE - PAD * 2);
    ctx.strokeStyle = "rgba(255,255,255,0.08)";
    ctx.lineWidth = 1;
    ctx.beginPath();
    for (let i = 1; i < 4; i += 1) {
      const t = PAD + ((SIZE - PAD * 2) * i) / 4;
      ctx.moveTo(Math.round(t) + 0.5, PAD);
      ctx.lineTo(Math.round(t) + 0.5, SIZE - PAD);
      ctx.moveTo(PAD, Math.round(t) + 0.5);
      ctx.lineTo(SIZE - PAD, Math.round(t) + 0.5);
    }
    ctx.stroke();
    // 直方图底衬（亮度分布，对数高度压动态范围）
    if (histogram && histogram.length === 256) {
      let max = 1;
      for (let i = 0; i < 256; i += 1) max = Math.max(max, histogram[i]);
      ctx.fillStyle = "rgba(255,255,255,0.14)";
      for (let i = 0; i < 256; i += 1) {
        const h = (Math.log2(1 + histogram[i]) / Math.log2(1 + max)) * (SIZE - PAD * 2) * 0.9;
        const x = PAD + (i / 255) * (SIZE - PAD * 2);
        ctx.fillRect(x, SIZE - PAD - h, Math.max(1, (SIZE - PAD * 2) / 256 - 0.5), h);
      }
    }
    // 恒等参考线
    ctx.strokeStyle = "rgba(255,255,255,0.15)";
    ctx.setLineDash([3, 3]);
    ctx.beginPath();
    const a = toPx({ x: 0, y: 0 });
    const b = toPx({ x: 1, y: 1 });
    ctx.moveTo(a.x, a.y);
    ctx.lineTo(b.x, b.y);
    ctx.stroke();
    ctx.setLineDash([]);
    // 曲线本体：预计算的 LUT 采样（与实际应用完全同一条数学，所见即所得）
    ctx.strokeStyle = "#0a84ff";
    ctx.lineWidth = 1.5;
    ctx.beginPath();
    for (let i = 0; i <= 255; i += 1) {
      const t = i / 255;
      const y = lutSample(local, i / 255);
      const p = toPx({ x: t, y });
      if (i === 0) ctx.moveTo(p.x, p.y);
      else ctx.lineTo(p.x, p.y);
    }
    ctx.stroke();
    // 控制点
    for (const p of local) {
      const s = toPx(p);
      ctx.fillStyle = "#ffffff";
      ctx.strokeStyle = "#1a1d26";
      ctx.lineWidth = 1;
      ctx.beginPath();
      ctx.arc(s.x, s.y, 4.5, 0, Math.PI * 2);
      ctx.fill();
      ctx.stroke();
    }
  };

  // 拖动期间用 ref 走 rAF 重绘；local 变化重绘一次
  useEffect(paint);

  const hitPoint = (mx: number, my: number): number => {
    for (let i = 0; i < local.length; i += 1) {
      const s = toPx(local[i]);
      if (Math.hypot(s.x - mx, s.y - my) <= 9) return i;
    }
    return -1;
  };

  const onPointerDown = (e: React.PointerEvent<HTMLCanvasElement>) => {
    const r = e.currentTarget.getBoundingClientRect();
    const mx = e.clientX - r.left;
    const my = e.clientY - r.top;
    const hit = hitPoint(mx, my);
    if (e.button === 2) {
      // 右键 = 删点（端点钉死）
      if (hit > 0 && hit < local.length - 1) set(local.filter((_, i) => i !== hit));
      return;
    }
    if (e.button !== 0) return;
    e.currentTarget.setPointerCapture(e.pointerId);
    if (hit >= 0) {
      dragRef.current = hit;
      return;
    }
    // 点空白 = 加点（插进 x 升序的正确位置并立即进入拖动）
    const c = toCurve(mx, my);
    const idx = local.findIndex((p) => p.x > c.x);
    const next = [...local];
    const insertAt = idx < 0 ? local.length : idx;
    next.splice(insertAt, 0, c);
    set(next);
    dragRef.current = insertAt;
  };

  const onPointerMove = (e: React.PointerEvent<HTMLCanvasElement>) => {
    const i = dragRef.current;
    if (i === null || i < 0) return;
    const r = e.currentTarget.getBoundingClientRect();
    const c = toCurve(e.clientX - r.left, e.clientY - r.top);
    setLocal((prev) => {
      // 端点 x 钉死（0/1），内点 x 夹在左右邻点之间
      const lo = i === 0 ? 0 : prev[i - 1].x + 0.01;
      const hi = i === prev.length - 1 ? 1 : prev[i + 1].x - 0.01;
      const next = prev.slice();
      next[i] = { x: Math.min(hi, Math.max(lo, c.x)), y: c.y };
      return sanitizeCurvePoints(next);
    });
  };

  const onPointerUp = () => {
    if (dragRef.current === null) return;
    dragRef.current = null;
    set(local); // 抬笔把最终形状同步给父级（拖动途中已实时同步，这里兜底收尾）
  };

  const histMax = useMemo(() => (histogram ? Math.round(histogram.reduce((a, b) => a + b, 0)) : 0), [histogram]);  return createPortal(
    <div className="le-modal-mask" onPointerDown={(e) => e.stopPropagation()}>
      <div className="le-modal le-curve-modal">
        <div className="le-modal-head">
          <span>{title}</span>
          <button type="button" title={m.curveEditor.doneTitle} onClick={onDone}>
            {m.curveEditor.done}
          </button>
        </div>
        <canvas
          ref={canvasRef}
          className="le-curve-canvas"
          style={{ width: SIZE, height: SIZE }}
          onPointerDown={onPointerDown}
          onPointerMove={onPointerMove}
          onPointerUp={onPointerUp}
          onPointerCancel={onPointerUp}
          onContextMenu={(e) => e.preventDefault()}
        />
        <div className="le-modal-foot">
          <span className="le-curve-hint">
            {m.curveEditor.hint}
            {histMax > 0 ? fmt(m.curveEditor.histogramSuffix, { px: histMax }) : ""}
          </span>
          <button type="button" title={m.curveEditor.resetTitle} onClick={() => set(identityCurvePoints())}>
            {m.curveEditor.reset}
          </button>
        </div>
      </div>
    </div>,
    document.body
  );
}

/** 曲线上 x 处的 y（与实际应用共用 buildCurveLut，保证预览=结果）。 */
function lutSample(points: CurvePoint[], x01: number): number {
  const lut = buildCurveLut(points);
  return lut[Math.min(255, Math.max(0, Math.round(x01 * 255)))] / 255;
}
