import { useEffect, useRef } from "react";
import { LAYER_EDITOR } from "../../config/settings";
import { fmt, msg } from "../../i18n/messages";
import { maskApplies, type LayerDoc } from "../../image/layerDoc";
import { maskedRegion } from "../../image/maskedRegion";
import type { Rect } from "../../image/layerPixels";
import { gridLineCoords } from "../../image/pencil";
import { applyCurveToImageData, buildCurveLut, isIdentityLut } from "../../image/curves";
import { rulerMajorStep, type Guide } from "../../image/guides";
import { maskBoundary, type EditorSelection } from "../../image/selection";
import { drawResampled, modeForDraw, type ResampleMode } from "../../image/resample";
import { docToScreen, screenToDoc, type EditorView, type FloatState, type StageSize } from "./useEditorLoop";

/**
 * 参考线拖拽反馈（纯视图态）：新建时画虚线预览、移动时线本体已在实时跟手，读数标签两者都跟着指针走。
 */
export interface GuideFeedback {
  kind: "create" | "move";
  axis: "h" | "v";
  /** 线位（画布坐标，已夹进画布） */
  pos: number;
  /** 指针屏幕坐标（读数标签的锚点） */
  sx: number;
  sy: number;
}

/**
 * 图层画布舞台（自绘 canvas）。
 *
 * 像素来源是**图层缓冲**（layerId → canvas），不是原始图片：编辑过的层 URL 已过期，
 * 用图渲染会看到编辑前的旧画面（"拖了但没动"的假象）。
 *
 * 绘制顺序（自下而上）：棋盘/底色 → 各层 → 画布边框 → 浮动块 → 选区蚂蚁线 → 框选橡皮筋
 * → 用户参考线 → 吸附指示线 → 标尺条。
 * 浮动块画在层之上、选区之下：它还没落进任何一层，但必须看得见。
 */
export function LayerStage({
  doc,
  view,
  stage,
  buffers,
  masks,
  maskEditId,
  maskOverlay = true,
  loadErrors,
  layerGizmo,
  resample,
  pixelVersion,
  selection,
  float,
  marquee,
  snapGuides,
  tool,
  grid,
  guides,
  showGuides,
  rulerVisible,
  guideFeedback,
  cursorStyle,
  tileMode,
  marqueeShape = "rect",
  cropPreview,
  overlays,
  innerRef,
  onPointerDown,
  onPointerMove,
  onPointerUp,
}: {
  doc: LayerDoc;
  view: EditorView;
  stage: StageSize;
  buffers: ReadonlyMap<string, HTMLCanvasElement>;
  /** 图层蒙版缓冲（layerId → canvas，与位图缓冲同尺寸同坐标系）；有蒙版的层经 destination-in 合成 */
  masks: ReadonlyMap<string, HTMLCanvasElement>;
  /** 正在编辑蒙版的层 id（处于蒙版编辑态时以红宝石覆盖层高亮遮罩，PS 体验） */
  maskEditId?: string | null;
  /** 是否开启红宝石蒙版覆盖层（PS Rubylith Overlay）；缺省 = true */
  maskOverlay?: boolean;
  /** 载入失败原因（层 id → 可读文案）：画红框 + 就地显示原因 */
  loadErrors: ReadonlyMap<string, string>;
  /**
   * 选中图层的缩放手柄框（画布坐标）：由编辑器给出 = 不透明外接框；null = 不画手柄。
   * 舞台不自己算几何，手柄与命中用的是同一个矩形（单源在 opaqueBounds）。
   */
  layerGizmo: { x: number; y: number; w: number; h: number } | null;
  /** 缩放重采样模式：图层/浮动块的预览与落地用同一判据（resample.modeForDraw） */
  resample: ResampleMode;
  /** 缓冲是原地改的，靠这个计数触发重绘 */
  pixelVersion: number;
  /** 当前选区：矩形（框选/全选）或掩码（椭圆选框）。 */
  selection: EditorSelection | null;
  float: FloatState | null;
  marquee: Rect | null;
  /** 吸附命中的画布参考线（画布坐标）；空数组 = 没吸到 */
  snapGuides: { x: number[]; y: number[] };
  /** 当前工具：决定舞台光标类名（.le-stage-<tool>） */
  tool: import("./useEditorLoop").EditorTool;
  /** 网格吸附开启时的网格线（画布坐标口径 {cell,ox,oy}）：像素画的格线可视化；null = 不画。 */
  grid?: { cell: number; ox: number; oy: number } | null;
  /** 用户参考线（PS Guides）：从标尺拖出的对齐辅助线；显隐由 showGuides 把关。 */
  guides?: Guide[];
  /** 参考线显隐（Ctrl+;）：隐藏时不画、不可抓、不吸附（PS 同口径）。 */
  showGuides?: boolean;
  /** 标尺条显隐（Ctrl+R）：只影响两条标尺，参考线照常可抓。 */
  rulerVisible?: boolean;
  /** 参考线拖拽反馈（新建虚线预览 + 读数标签）；null = 无拖拽。 */
  guideFeedback?: GuideFeedback | null;
  /** 选框橡皮筋的形状：椭圆选框拖动时画内切椭圆（缺省矩形）。 */
  marqueeShape?: "rect" | "ellipse";
  /**
   * 蒙版外扩裁剪预览（移除拆图弹窗开着且后端支持外扩时给值）：每项一个画布坐标矩形，
   * 画虚线框 + 左上角标签。纯提示层，不接指针；null/空 = 不画。
   */
  cropPreview?: { rect: { x: number; y: number; w: number; h: number }; color: string; label: string }[] | null;
  /** 画布叠加层（外壳插件登记的 DOM 层，画布内容之上、标尺之下；容器穿透指针，层内交互元素自开）。 */
  overlays?: import("./shell/contract").CanvasOverlayDef[];
  /** 参考线/标尺悬停时的光标覆盖（col-resize 等）；null = 按 CSS 类走。 */
  cursorStyle?: string | null;
  /**
   * 平铺模式（无缝贴图预览）：画布按 3×3 重复拼接显示，中间是原图本体、
   * 周围八格是它的重复——检查接缝用。本组件只负责"画九份 + 接缝线"。
   */
  tileMode?: boolean;
  innerRef: React.RefObject<HTMLDivElement | null>;
  onPointerDown: (e: React.PointerEvent<HTMLDivElement>) => void;
  onPointerMove: (e: React.PointerEvent<HTMLDivElement>) => void;
  onPointerUp: (e: React.PointerEvent<HTMLDivElement>) => void;
}) {
  const canvasRef = useRef<HTMLCanvasElement>(null);
  const rafRef = useRef<number | null>(null);
  const dashRef = useRef(0);
  /** 标尺条（上/左两条）：自绘刻度，指针过境画位置指示线。 */
  const rulerTopRef = useRef<HTMLCanvasElement>(null);
  const rulerLeftRef = useRef<HTMLCanvasElement>(null);
  const cursorPosRef = useRef<{ x: number; y: number } | null>(null);
  const dprRef = useRef(1);
  const viewRef = useRef(view);
  viewRef.current = view;

  /** 画一帧（蚂蚁线动画会重复调它）。 */
  const paint = () => {
    const canvas = canvasRef.current;
    if (!canvas || stage.w <= 0 || stage.h <= 0) return;
    const ctx = canvas.getContext("2d");
    if (!ctx) return;
    const { zoom } = view;
    const p0 = docToScreen(view, stage, 0, 0);
    const cw = doc.canvas.w * zoom;
    const ch = doc.canvas.h * zoom;
    // 平铺模式（无缝贴图）：绘制域 = 3×3 个画布位面，(0,0) 格是原图本体。
    // 只画视口内的部分（下面 vx/vy 已按扩大的域裁），工作量仍与放大倍数无关。
    const tileRange: readonly number[] = tileMode ? [-1, 0, 1] : [0];
    // domain 原点 = 绘制域（平铺 3×3 / 单格 1×1）左上角；plane 原点 = 中间格（原图本体）左上角。
    // 两者的差正好是一个画布位面——层循环里的格原点永远从 plane 原点起算，别拿 domain 原点算
    // （单格模式下差一个 cw，层会被画到 clip 外，画面全空，实测踩到）。
    const domainX = p0.x - (tileMode ? cw : 0);
    const domainY = p0.y - (tileMode ? ch : 0);
    const fullW = tileMode ? cw * 3 : cw;
    const fullH = tileMode ? ch * 3 : ch;
    // 画布域 ∩ 视口的屏幕矩形：棋盘/图层只画屏幕内的部分——
    // 棋盘曾按"放大后的整张图"逐格画（800% 下每帧约 200 万格，且 60ms 蚂蚁线动画让代价常驻），
    // 图层整张贴再靠 clip 裁——大图高倍缩放必卡。裁到视口后工作量与放大倍数无关。
    const vx0 = Math.max(0, domainX);
    const vy0 = Math.max(0, domainY);
    const vx1 = Math.min(stage.w, domainX + fullW);
    const vy1 = Math.min(stage.h, domainY + fullH);
    const viewW = vx1 - vx0;
    const viewH = vy1 - vy0;
    const canvasOffscreen = viewW <= 0 || viewH <= 0;

    ctx.clearRect(0, 0, stage.w, stage.h);

    // 画布底色 / 棋盘（只在"绘制域 ∩ 视口"内画；出界露出舞台底，视觉上就是"画布边界"）。
    // 平铺模式逐格画：棋盘原点锚每格自己的左上角，九格的格子随图重复，接缝处棋盘也连续。
    if (!canvasOffscreen) {
      if (tileMode) {
        for (const ky of tileRange) {
          for (const kx of tileRange) {
            const tx = p0.x + kx * cw;
            const ty = p0.y + ky * ch;
            const bx1 = Math.min(vx1, tx + cw);
            const by1 = Math.min(vy1, ty + ch);
            const bx0 = Math.max(vx0, tx);
            const by0 = Math.max(vy0, ty);
            if (bx1 <= bx0 || by1 <= by0) continue;
            if (doc.canvas.bg) {
              ctx.fillStyle = doc.canvas.bg;
              ctx.fillRect(bx0, by0, bx1 - bx0, by1 - by0);
            } else {
              drawChecker(ctx, bx0, by0, bx1 - bx0, by1 - by0, Math.round(tx), Math.round(ty));
            }
          }
        }
      } else if (doc.canvas.bg) {
        ctx.fillStyle = doc.canvas.bg;
        ctx.fillRect(vx0, vy0, viewW, viewH);
      } else {
        drawChecker(ctx, vx0, vy0, viewW, viewH, Math.round(p0.x), Math.round(p0.y));
      }
    }

    // 各层：按矩形把缓冲铺上去，出绘制域部分统一裁掉。
    // 平铺模式 = 每层画 9 份（同源偏移 ±cw/ch）；有蒙版的层经 destination-in（alpha 口径：
    // 蒙版不透明 = 显露、透明 = 遮蔽，半透明 = 部分显露）；曲线层把已累积画面就地过 LUT。
    ctx.save();
    ctx.beginPath();
    ctx.rect(domainX, domainY, fullW, fullH);
    ctx.clip();
    ctx.imageSmoothingEnabled = false;
    /** 曲线层就地应用：把该格视口内已画好的画面快照 → 过 LUT → 写回（与导出合成同一份 LUT 数学）。 */
    const applyCurveTile = (lut: Uint8Array, bx0: number, by0: number, bw: number, bh: number) => {
      if (bw <= 0 || bh <= 0) return;
      const dpr = dprRef.current;
      const dx = Math.floor(bx0 * dpr);
      const dy = Math.floor(by0 * dpr);
      const dw = Math.ceil((bx0 + bw) * dpr) - dx;
      const dh = Math.ceil((by0 + bh) * dpr) - dy;
      if (dw <= 0 || dh <= 0) return;
      const tmp = document.createElement("canvas");
      tmp.width = dw;
      tmp.height = dh;
      const tctx = tmp.getContext("2d", { willReadFrequently: true });
      if (!tctx) return;
      tctx.drawImage(canvas, dx, dy, dw, dh, 0, 0, dw, dh);
      const img = tctx.getImageData(0, 0, dw, dh);
      applyCurveToImageData(img, lut);
      tctx.putImageData(img, 0, 0);
      ctx.save();
      ctx.setTransform(1, 0, 0, 1, 0, 0);
      ctx.imageSmoothingEnabled = false;
      ctx.drawImage(tmp, dx, dy);
      ctx.restore();
    };
    for (const layer of doc.layers) {
      if (!layer.visible || layer.w <= 0 || layer.h <= 0) continue;
      if ((layer.kind ?? "pixel") === "curve") {
        if (!layer.curvePoints || layer.curvePoints.length < 2) continue;
        const lut = buildCurveLut(layer.curvePoints);
        if (isIdentityLut(lut)) continue;
        for (const ky of tileRange) {
          for (const kx of tileRange) {
            const tx = p0.x + kx * cw;
            const ty = p0.y + ky * ch;
            const bx0 = Math.max(vx0, tx);
            const by0 = Math.max(vy0, ty);
            const bx1 = Math.min(vx1, tx + cw);
            const by1 = Math.min(vy1, ty + ch);
            applyCurveTile(lut, bx0, by0, bx1 - bx0, by1 - by0);
          }
        }
        continue;
      }
      const buf = buffers.get(layer.id);
      // 蒙版参与显影的条件：开关开着；或者正在带覆盖层编辑它（停用的蒙版也得看得见自己在涂什么）
      const maskShown = maskApplies(layer) || (layer.hasMask === true && maskEditId === layer.id && maskOverlay);
      const mask = maskShown ? masks.get(layer.id) : undefined;
      for (const ky of tileRange) {
        for (const kx of tileRange) {
          // 这一格画布位面在屏幕上的矩形（与视口的交集 = 真正要画的部分）
          const tx = p0.x + kx * cw;
          const ty = p0.y + ky * ch;
          const bx1 = Math.min(vx1, tx + cw);
          const by1 = Math.min(vy1, ty + ch);
          const bx0 = Math.max(vx0, tx);
          const by0 = Math.max(vy0, ty);
          if (bx1 <= bx0 || by1 <= by0) continue;
          const r = docToScreen(view, stage, layer.x, layer.y);
          r.x += kx * cw;
          r.y += ky * ch;
          if (!buf) {
            // 未就绪的层画占位框（只在原图本体那格画，八份重复画框没有意义）：
            // **红=载入失败**（可重试）、灰=载入中。绝不默默当它不存在。
            if (kx !== 0 || ky !== 0) continue;
            const reason = loadErrors.get(layer.id);
            ctx.strokeStyle = reason ? "#ff453a" : "rgba(255,255,255,0.5)";
            ctx.setLineDash(reason ? [] : [4, 3]);
            ctx.lineWidth = reason ? 2 : 1;
            ctx.strokeRect(r.x, r.y, layer.w * zoom, layer.h * zoom);
            ctx.setLineDash([]);
            if (reason) {
              ctx.fillStyle = "rgba(255,69,58,0.95)";
              ctx.font = "12px sans-serif";
              ctx.fillText(fmt(msg().layerEditor.stage.loadFailed, { name: layer.name, reason: reason.slice(0, 60) }), r.x + 8, r.y + 18);
            }
            continue;
          }
          // 缓冲像素 → 屏幕像素的系数 = 层缩放比 × 视图缩放。层框被缩放过（layer.w ≠ 缓冲宽）时
          // 缓冲必须拉伸铺进层框——与导出合成（layerCompose）、两级坐标换算（layerPixels）同一口径；
          // 漏乘比例的表现就是"缩放工具拉完只有框变大、像素不动"。
          const pxX = (layer.w / buf.width) * zoom;
          const pxY = (layer.h / buf.height) * zoom;
          // 只贴屏幕内的源区（9 参 drawImage）：源坐标 = 屏幕 ∩ 视口 反算回缓冲像素，
          // 目的地就是那段屏幕矩形——放大 800% 时也只采屏幕上看得见的那几十万像素。
          const sx0 = (bx0 - r.x) / pxX;
          const sy0 = (by0 - r.y) / pxY;
          const sx1 = (bx1 - r.x) / pxX;
          const sy1 = (by1 - r.y) / pxY;
          const ix0 = Math.max(0, Math.floor(sx0));
          const iy0 = Math.max(0, Math.floor(sy0));
          const ix1 = Math.min(buf.width, Math.ceil(sx1));
          const iy1 = Math.min(buf.height, Math.ceil(sy1));
          if (ix1 <= ix0 || iy1 <= iy0) continue;
          const dw = (ix1 - ix0) * pxX;
          const dh = (iy1 - iy0) * pxY;
          const dx = r.x + ix0 * pxX;
          const dy = r.y + iy0 * pxY;
          // 重采样：层框真的被缩放（≠ 缓冲尺寸）才用所选插值，与导出合成同一判据；智能图层使用高质量重采样
          const lmode = layer.kind === "smart"
            ? (resample === "nearest" ? "bicubic" : resample)
            : modeForDraw(resample, buf.width, buf.height, layer.w, layer.h);
          if (mask && mask.width > 0 && mask.height > 0) {
            // 蒙版裁切在**缓冲原分辨率**下做（maskedRegion，与导出合成同一实现），裁出的片段再用与无蒙版
            // 完全相同的「源区 → 屏幕矩形」铺上去：开 / 关蒙版不改变任何像素的落点，高分屏也不掉分辨率。
            const sw = ix1 - ix0;
            const sh = iy1 - iy0;
            const alpha = Math.min(1, Math.max(0, layer.opacity));
            const clipped = maskedRegion(buf, mask, ix0, iy0, sw, sh);
            if (maskEditId === layer.id && maskOverlay) {
              // 蒙版编辑态（PS 快速蒙版体验）：
              ctx.save();
              // 1. 底层以 25% 半透明轻度绘制原图，让被遮蔽的区域依然隐约透出轮廓（方便对齐细节），
              //    再贴上未遮罩部分的 100% 清晰原图
              ctx.globalAlpha = alpha * 0.25;
              drawResampled(ctx, buf, ix0, iy0, sw, sh, dx, dy, dw, dh, lmode);
              ctx.globalAlpha = alpha;
              drawResampled(ctx, clipped, 0, 0, sw, sh, dx, dy, dw, dh, lmode);
              // 2. 被遮罩区域覆盖半透明墨绿色（比纯绿黑一点，不刺眼且边缘分明）
              const green = maskedRegion(buf, mask, ix0, iy0, sw, sh, { fill: "#1b663b", op: "destination-out" });
              ctx.globalAlpha = alpha * 0.6;
              drawResampled(ctx, green, 0, 0, sw, sh, dx, dy, dw, dh, lmode);
              ctx.restore();
            } else {
              // 非蒙版编辑态：纯 destination-in 裁切结果，不残留任何绿色覆盖层
              ctx.globalAlpha = alpha;
              drawResampled(ctx, clipped, 0, 0, sw, sh, dx, dy, dw, dh, lmode);
            }
          } else {
            ctx.globalAlpha = Math.min(1, Math.max(0, layer.opacity));
            drawResampled(ctx, buf, ix0, iy0, ix1 - ix0, iy1 - iy0, dx, dy, dw, dh, lmode);
          }
        }
      }
    }
    ctx.globalAlpha = 1;
    ctx.restore();

    // 平铺接缝线：格与格的分界（即原图四条边），提示"这里就是要检查的接缝"。
    if (tileMode && !canvasOffscreen) {
      ctx.save();
      ctx.beginPath();
      ctx.rect(vx0, vy0, viewW, viewH);
      ctx.clip();
      ctx.strokeStyle = "rgba(255,255,255,0.22)";
      ctx.lineWidth = 1;
      ctx.setLineDash([6, 4]);
      ctx.beginPath();
      for (const k of [1, 2]) {
        const gx = Math.round(p0.x + k * cw) + 0.5;
        const gy = Math.round(p0.y + k * ch) + 0.5;
        ctx.moveTo(gx, vy0);
        ctx.lineTo(gx, vy1);
        ctx.moveTo(vx0, gy);
        ctx.lineTo(vx1, gy);
      }
      ctx.stroke();
      ctx.setLineDash([]);
      ctx.restore();
    }

    // 画布边框
    ctx.strokeStyle = "rgba(255,255,255,0.35)";
    ctx.lineWidth = 1;
    ctx.strokeRect(p0.x + 0.5, p0.y + 0.5, cw - 1, ch - 1);

    // 浮动块：还没落进层，画在层之上。
    // **必须裁到"落定时会被写入的范围"（画布 ∩ 目标层框）**：浮动块落定时的写入会被层缓冲
    // 边界裁掉，若这里不裁，用户会看到黄色框拖到层外，落定后内容却消失——所见非所得。
    if (float) {
      const target = doc.layers.find((l) => l.id === float.layerId);
      const fr = docToScreen(view, stage, float.dest.x, float.dest.y);
      const fw = float.dest.w * zoom;
      const fh = float.dest.h * zoom;
      ctx.save();
      ctx.beginPath();
      if (target) {
        const tr = docToScreen(view, stage, target.x, target.y);
        // 与画布矩形的交集（两层矩形取交 = 真正会被写入的范围）
        const x0 = Math.max(p0.x, tr.x);
        const y0 = Math.max(p0.y, tr.y);
        const x1 = Math.min(p0.x + cw, tr.x + target.w * zoom);
        const y1 = Math.min(p0.y + ch, tr.y + target.h * zoom);
        if (x1 <= x0 || y1 <= y0) {
          ctx.restore();
          return;
        }
        ctx.rect(x0, y0, x1 - x0, y1 - y0);
      } else {
        ctx.rect(p0.x, p0.y, cw, ch);
      }
      ctx.clip();
      // 预览与落定同一判据：落点换算到缓冲像素尺寸后，与源尺寸比较决定是否用所选插值
      const tb = target ? buffers.get(target.id) : undefined;
      const toBufX = tb && target && target.w > 0 ? tb.width / target.w : 1;
      const toBufY = tb && target && target.h > 0 ? tb.height / target.h : 1;
      const fmode = modeForDraw(
        resample,
        float.canvas.width,
        float.canvas.height,
        float.dest.w * toBufX,
        float.dest.h * toBufY
      );
      drawResampled(ctx, float.canvas, 0, 0, float.canvas.width, float.canvas.height, fr.x, fr.y, fw, fh, fmode);
      ctx.restore();

      // 框与手柄画在裁剪之外（它们是 UI 提示，要指示实际落点）
      ctx.strokeStyle = "#ffd60a";
      ctx.lineWidth = 1.5;
      ctx.strokeRect(fr.x, fr.y, fw, fh);
      drawHandles(ctx, fr.x, fr.y, fw, fh, "#ffd60a");
    }

    // 选中图层的缩放手柄：**只在缩放工具且无选区时出现**（由编辑器给出几何 layerGizmo）。
    // 框贴的是图层的不透明外接框（不含全透明留白），手柄与命中同源。
    const gizmo = layerGizmo && layerGizmo.w > 0 && layerGizmo.h > 0 ? layerGizmo : null;
    if (gizmo) {
      const gr = docToScreen(view, stage, gizmo.x, gizmo.y);
      const gw = gizmo.w * zoom;
      const gh = gizmo.h * zoom;
      ctx.strokeStyle = "#34c759";
      ctx.lineWidth = 1;
      ctx.setLineDash([5, 3]);
      ctx.strokeRect(gr.x + 0.5, gr.y + 0.5, gw, gh);
      ctx.setLineDash([]);
      drawHandles(ctx, gr.x, gr.y, gw, gh, "#34c759");
    }

    // 选区蚂蚁线：矩形沿边框走虚线；掩码（魔棒）沿**边界像素**逐点走棋盘明暗（同一相位动画）。
    if (selection) {
      if (selection.kind === "rect" && selection.rect.w > 0 && selection.rect.h > 0) {
        const sr = docToScreen(view, stage, selection.rect.x, selection.rect.y);
        const sw = selection.rect.w * zoom;
        const sh = selection.rect.h * zoom;
        ctx.lineWidth = 1;
        ctx.setLineDash([]);
        ctx.strokeStyle = "rgba(0,0,0,0.85)";
        ctx.strokeRect(sr.x + 0.5, sr.y + 0.5, sw, sh);
        ctx.setLineDash([4, 4]);
        ctx.lineDashOffset = -dashRef.current;
        ctx.strokeStyle = "#ffffff";
        ctx.strokeRect(sr.x + 0.5, sr.y + 0.5, sw, sh);
        ctx.setLineDash([]);
        ctx.lineDashOffset = 0;
      } else if (selection.kind === "mask") {
        const mask = selection.mask;
        // 边界像素列表按掩码身份缓存在 selection.ts（蚂蚁线 60ms 一帧，逐帧重扫大图不可接受）；
        // 这里只画屏幕内的点（屏外的画了也看不见，纯烧帧）。
        const boundary = maskBoundary(mask);
        for (const p of boundary) {
          const s = docToScreen(view, stage, p.x, p.y);
          if (s.x < -2 || s.y < -2 || s.x > stage.w + 2 || s.y > stage.h + 2) continue;
          ctx.fillStyle = (p.x + p.y + Math.floor(dashRef.current)) & 1 ? "#ffffff" : "rgba(0,0,0,0.9)";
          ctx.fillRect(s.x, s.y, Math.max(1, zoom), Math.max(1, zoom));
        }
      }
    }

    // 框选橡皮筋
    if (marquee && marquee.w > 0 && marquee.h > 0) {
      const mr = docToScreen(view, stage, marquee.x, marquee.y);
      const mw = marquee.w * zoom;
      const mh = marquee.h * zoom;
      ctx.fillStyle = "rgba(10,132,255,0.12)";
      ctx.strokeStyle = "#0a84ff";
      ctx.setLineDash([5, 4]);
      ctx.lineWidth = 1;
      if (marqueeShape === "ellipse") {
        // 椭圆选框：画外接框的内切椭圆（与 ellipseToMask 落成的形状一致）
        ctx.beginPath();
        ctx.ellipse(mr.x + mw / 2, mr.y + mh / 2, mw / 2, mh / 2, 0, 0, Math.PI * 2);
        ctx.fill();
        ctx.stroke();
      } else {
        ctx.fillRect(mr.x, mr.y, mw, mh);
        ctx.strokeRect(mr.x + 0.5, mr.y + 0.5, mw, mh);
      }
      ctx.setLineDash([]);
    }

    // 用户参考线（PS Guides）：贯穿整个舞台的青色细线（PS 参考线画满窗口，不只画布内）。
    // 画在橡皮筋之上、吸附指示线之下；隐藏（Ctrl+;）时整个跳过。
    if (showGuides && guides && guides.length > 0) {
      ctx.lineWidth = 1;
      ctx.strokeStyle = "rgba(0,229,255,0.9)";
      for (const g of guides) {
        if (g.axis === "v") {
          const sx = Math.round(docToScreen(view, stage, g.pos, 0).x) + 0.5;
          ctx.beginPath();
          ctx.moveTo(sx, 0);
          ctx.lineTo(sx, stage.h);
          ctx.stroke();
        } else {
          const sy = Math.round(docToScreen(view, stage, 0, g.pos).y) + 0.5;
          ctx.beginPath();
          ctx.moveTo(0, sy);
          ctx.lineTo(stage.w, sy);
          ctx.stroke();
        }
      }
    }

    // 参考线拖拽反馈：新建 = 虚线预览（移动时线本体已实时跟手，不再叠虚线）；读数标签走 DOM。
    if (guideFeedback && guideFeedback.kind === "create") {
      ctx.lineWidth = 1;
      ctx.setLineDash([6, 4]);
      ctx.strokeStyle = "rgba(0,229,255,0.9)";
      if (guideFeedback.axis === "v") {
        const sx = Math.round(docToScreen(view, stage, guideFeedback.pos, 0).x) + 0.5;
        ctx.beginPath();
        ctx.moveTo(sx, 0);
        ctx.lineTo(sx, stage.h);
        ctx.stroke();
      } else {
        const sy = Math.round(docToScreen(view, stage, 0, guideFeedback.pos).y) + 0.5;
        ctx.beginPath();
        ctx.moveTo(0, sy);
        ctx.lineTo(stage.w, sy);
        ctx.stroke();
      }
      ctx.setLineDash([]);
    }

    // 吸附指示线：贯穿整个舞台的亮线，告诉用户"现在吸到哪条线了"。
    // 画在最上层（它是临时的操作反馈，不该被内容盖住）。
    if (snapGuides.x.length || snapGuides.y.length) {
      ctx.strokeStyle = "#ff375f";
      ctx.lineWidth = 1;
      for (const gx of snapGuides.x) {
        const sx = Math.round(docToScreen(view, stage, gx, 0).x) + 0.5;
        ctx.beginPath();
        ctx.moveTo(sx, 0);
        ctx.lineTo(sx, stage.h);
        ctx.stroke();
      }
      for (const gy of snapGuides.y) {
        const sy = Math.round(docToScreen(view, stage, 0, gy).y) + 0.5;
        ctx.beginPath();
        ctx.moveTo(0, sy);
        ctx.lineTo(stage.w, sy);
        ctx.stroke();
      }
    }

    // 网格线（网格吸附开着时）：画在层之上、提示之下，裁进画布。
    // 密度护栏：一格屏幕尺寸 < 4px 时线多到糊成一片，直接不画（放大回来即出现）。
    if (grid && grid.cell >= 1 && grid.cell * zoom >= 4) {
      ctx.save();
      ctx.beginPath();
      ctx.rect(p0.x, p0.y, cw, ch);
      ctx.clip();
      ctx.strokeStyle = "rgba(255,255,255,0.18)";
      ctx.lineWidth = 1;
      ctx.beginPath();
      for (const gx of gridLineCoords(doc.canvas.w, grid.cell, grid.ox)) {
        const sx = Math.round(docToScreen(view, stage, gx, 0).x) + 0.5;
        ctx.moveTo(sx, p0.y);
        ctx.lineTo(sx, p0.y + ch);
      }
      for (const gy of gridLineCoords(doc.canvas.h, grid.cell, grid.oy)) {
        const sy = Math.round(docToScreen(view, stage, 0, gy).y) + 0.5;
        ctx.moveTo(p0.x, sy);
        ctx.lineTo(p0.x + cw, sy);
      }
      ctx.stroke();
      ctx.restore();
    }

    // 蒙版外扩裁剪预览：虚线框 + 左上角标签（标签底框保证任何底色上都读得清）。
    if (cropPreview && cropPreview.length > 0) {
      ctx.save();
      ctx.lineWidth = 1.5;
      ctx.setLineDash([6, 4]);
      ctx.font = "12px sans-serif";
      ctx.textBaseline = "top";
      for (const item of cropPreview) {
        const tl = docToScreen(view, stage, item.rect.x, item.rect.y);
        ctx.strokeStyle = item.color;
        ctx.strokeRect(Math.round(tl.x) + 0.5, Math.round(tl.y) + 0.5, item.rect.w * zoom, item.rect.h * zoom);
        const tagW = ctx.measureText(item.label).width + 8;
        ctx.setLineDash([]);
        ctx.fillStyle = "rgba(0,0,0,0.6)";
        ctx.fillRect(Math.round(tl.x), Math.round(tl.y), tagW, 16);
        ctx.fillStyle = item.color;
        ctx.fillText(item.label, Math.round(tl.x) + 4, Math.round(tl.y) + 2);
        ctx.setLineDash([6, 4]);
      }
      ctx.restore();
    }
  };

  /**
   * 最新一版的绘制函数（每次渲染刷新）。
   *
   * 蚂蚁线动画循环必须通过它调绘制，**不能直接闭包捕获 `paint`**：动画的 effect 只依赖
   * `selection`，一旦捕获了创建时的 `paint`，它就永远用那一刻的 `view` 重绘——
   * 表现是缩放读数变了、画布却一直按旧倍率画（缩放"坏了"），而主渲染画对的帧会被动画循环
   * 每 60ms 覆盖回去，极难从截图上看出是谁覆盖的。
   */
  const paintRef = useRef(paint);
  paintRef.current = paint;

  // 尺寸/DPR（只在尺寸变化时重设，避免每帧清空画布导致闪烁）
  useEffect(() => {
    const canvas = canvasRef.current;
    if (!canvas || stage.w <= 0 || stage.h <= 0) return;
    const dpr = Math.min(3, window.devicePixelRatio || 1);
    dprRef.current = dpr;
    canvas.width = Math.round(stage.w * dpr);
    canvas.height = Math.round(stage.h * dpr);
    canvas.style.width = `${stage.w}px`;
    canvas.style.height = `${stage.h}px`;
    const ctx = canvas.getContext("2d");
    if (!ctx) return;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    paint();
    // paint 每次渲染都是新函数（读最新 props）；这里只需在依赖变化时重画
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [stage.w, stage.h, doc, view, buffers, masks, maskEditId, maskOverlay, loadErrors, layerGizmo, resample, pixelVersion, selection, float, marquee, grid, guides, showGuides, guideFeedback, tileMode, marqueeShape, cropPreview]);

  // 有选区时跑蚂蚁线动画（无选区不占帧）。绘制一律走 paintRef：见它的说明。
  useEffect(() => {
    if (!selection) return;
    const tick = () => {
      dashRef.current = (dashRef.current + 0.35) % 8;
      if (rafRef.current === null) {
        rafRef.current = requestAnimationFrame(() => {
          rafRef.current = null;
          paintRef.current();
        });
      }
      timer = window.setTimeout(tick, 60);
    };
    let timer = window.setTimeout(tick, 60);
    return () => {
      window.clearTimeout(timer);
      if (rafRef.current !== null) cancelAnimationFrame(rafRef.current);
      rafRef.current = null;
    };
  }, [selection]);

  /**
   * 标尺条（PS 口径）：上/左两条，像素刻度，主刻度按 1-2-5 阶梯随缩放自适应（密了自动跳大档），
   * 画布跨度在标尺上有浅色带（一眼看出文档范围），指针过境画指示线。
   * 只在 rulerVisible 时由 effect/trackCursor 调；不挂任何指针事件（事件穿透到舞台，
   * 参考线手势由 LayerEditor 按屏幕位置路由）。
   */
  const drawRulers = () => {
    const R = LAYER_EDITOR.rulerSizePx;
    const dpr = dprRef.current;
    const { zoom } = view;
    const draw = (cv: HTMLCanvasElement | null, horizontal: boolean) => {
      if (!cv) return;
      const w = horizontal ? stage.w : R;
      const h = horizontal ? R : stage.h;
      if (w <= 0 || h <= 0) return;
      const pw = Math.round(w * dpr);
      const ph = Math.round(h * dpr);
      if (cv.width !== pw || cv.height !== ph) {
        cv.width = pw;
        cv.height = ph;
        cv.style.width = `${w}px`;
        cv.style.height = `${h}px`;
      }
      const ctx = cv.getContext("2d");
      if (!ctx) return;
      ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
      ctx.clearRect(0, 0, w, h);
      // 条底 + 画布跨度浅带（PS 标尺同样标出文档范围）
      ctx.fillStyle = "#191c24";
      ctx.fillRect(0, 0, w, h);
      const p00 = docToScreen(view, stage, 0, 0);
      const span = horizontal ? doc.canvas.w * zoom : doc.canvas.h * zoom;
      ctx.fillStyle = "rgba(255,255,255,0.06)";
      if (horizontal) ctx.fillRect(p00.x, 0, span, h);
      else ctx.fillRect(0, p00.y, w, span);

      // 刻度：主刻度带数字，次刻度 1/5 步长（屏幕上太密就不画）
      const step = rulerMajorStep(zoom, LAYER_EDITOR.rulerTickMinPx);
      const minor = step / 5;
      const lo = horizontal ? screenToDoc(view, stage, 0, 0).x : screenToDoc(view, stage, 0, 0).y;
      const hi = horizontal ? screenToDoc(view, stage, w, 0).x : screenToDoc(view, stage, 0, h).y;
      const edge = horizontal ? h : w; // 内缘（面向画布一侧）
      ctx.lineWidth = 1;
      ctx.strokeStyle = "rgba(255,255,255,0.45)";
      ctx.fillStyle = "rgba(255,255,255,0.55)";
      ctx.font = "9px ui-sans-serif, system-ui, sans-serif";
      const tickAt = (v: number, len: number) => {
        const s = Math.round((horizontal ? docToScreen(view, stage, v, 0).x : docToScreen(view, stage, 0, v).y)) + 0.5;
        ctx.beginPath();
        if (horizontal) {
          ctx.moveTo(s, edge - len);
          ctx.lineTo(s, edge - 1);
        } else {
          ctx.moveTo(edge - len, s);
          ctx.lineTo(edge - 1, s);
        }
        ctx.stroke();
      };
      const labelAt = (v: number) => {
        const s = horizontal ? docToScreen(view, stage, v, 0).x : docToScreen(view, stage, 0, v).y;
        const text = String(Math.round(v));
        if (horizontal) {
          ctx.fillText(text, s + 3, edge - 11);
        } else {
          ctx.save();
          ctx.translate(edge - 11, s - 3);
          ctx.rotate(-Math.PI / 2);
          ctx.fillText(text, 0, 0);
          ctx.restore();
        }
      };
      if (minor * zoom >= 5) {
        for (let v = Math.floor(lo / minor) * minor; v <= hi + minor; v += minor) tickAt(v, 4);
      }
      for (let v = Math.floor(lo / step) * step; v <= hi + step; v += step) {
        tickAt(v, 8);
        labelAt(v);
      }
      // 内缘分隔线
      ctx.strokeStyle = "#2e313c";
      ctx.beginPath();
      if (horizontal) {
        ctx.moveTo(0, h - 0.5);
        ctx.lineTo(w, h - 0.5);
      } else {
        ctx.moveTo(w - 0.5, 0);
        ctx.lineTo(w - 0.5, h);
      }
      ctx.stroke();
      // 指针指示线（PS 同款）：指到哪条画布坐标，标尺上就亮到哪
      const pos = cursorPosRef.current;
      if (pos) {
        ctx.strokeStyle = "rgba(255,255,255,0.85)";
        ctx.beginPath();
        if (horizontal) {
          ctx.moveTo(Math.round(pos.x) + 0.5, 0);
          ctx.lineTo(Math.round(pos.x) + 0.5, h);
        } else {
          ctx.moveTo(0, Math.round(pos.y) + 0.5);
          ctx.lineTo(w, Math.round(pos.y) + 0.5);
        }
        ctx.stroke();
      }
    };
    draw(rulerTopRef.current, true);
    draw(rulerLeftRef.current, false);
  };

  useEffect(() => {
    if (!rulerVisible) return;
    drawRulers();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [rulerVisible, stage.w, stage.h, view, doc.canvas.w, doc.canvas.h]);

  /** 指针位只进 ref + 重画标尺（不 setState）：标尺读数跟手但不能拖累整编辑器的渲染。 */
  const trackCursor = (e: React.PointerEvent<HTMLDivElement>) => {
    const r = e.currentTarget.getBoundingClientRect();
    cursorPosRef.current = { x: e.clientX - r.left, y: e.clientY - r.top };
    if (rulerVisible) drawRulers();
  };

  return (
    <div
      className={`le-stage le-stage-${tool}`}
      ref={innerRef}
      style={cursorStyle ? { cursor: cursorStyle } : undefined}
      onPointerDown={(e) => {
        trackCursor(e);
        onPointerDown(e);
      }}
      onPointerMove={(e) => {
        trackCursor(e);
        onPointerMove(e);
      }}
      onPointerUp={onPointerUp}
      onPointerCancel={onPointerUp}
      onLostPointerCapture={onPointerUp}
      onPointerLeave={() => {
        cursorPosRef.current = null;
        if (rulerVisible) drawRulers();
      }}
    >
      <canvas ref={canvasRef} className="le-canvas" />
      {overlays && overlays.length > 0 && (
        <div
          className="le-stage-overlays"
          style={{ position: "absolute", inset: 0, pointerEvents: "none", zIndex: 3 }}
        >
          {overlays.map((o) => (
            <div key={o.id} style={{ position: "absolute", inset: 0 }}>
              {o.render({ toScreen: (x, y) => docToScreen(view, stage, x, y), zoom: view.zoom })}
            </div>
          ))}
        </div>
      )}
      {rulerVisible && (
        <>
          <canvas ref={rulerTopRef} className="le-ruler le-ruler-top" />
          <canvas ref={rulerLeftRef} className="le-ruler le-ruler-left" />
          <div className="le-ruler-corner" />
        </>
      )}
      {guideFeedback && (
        <div className="le-guide-label" style={{ left: guideFeedback.sx + 14, top: guideFeedback.sy + 14 }}>
          {guideFeedback.axis === "h" ? "Y " : "X "}
          {Math.round(guideFeedback.pos)}
        </div>
      )}
    </div>
  );
}

/** 8 手柄（与裁剪共用命中几何命名，便于共用 hitTestRectHandle）。 */
function drawHandles(ctx: CanvasRenderingContext2D, x: number, y: number, w: number, h: number, color: string) {
  const hs = LAYER_EDITOR.handleSizePx;
  ctx.fillStyle = color;
  ctx.strokeStyle = "#1a1d26";
  ctx.lineWidth = 1;
  for (const [hx, hy] of handlePoints(x, y, w, h)) {
    ctx.fillRect(hx - hs / 2, hy - hs / 2, hs, hs);
    ctx.strokeRect(hx - hs / 2 + 0.5, hy - hs / 2 + 0.5, hs - 1, hs - 1);
  }
}

export function handlePoints(x: number, y: number, w: number, h: number): [number, number][] {
  return [
    [x, y],
    [x + w / 2, y],
    [x + w, y],
    [x + w, y + h / 2],
    [x + w, y + h],
    [x + w / 2, y + h],
    [x, y + h],
    [x, y + h / 2],
  ];
}

/**
 * 棋盘衬底（透明区可视）。格宽固定屏幕像素（不随缩放变），原点锚在画布左上角（PS 口径）。
 * 只画调用方给的"画布 ∩ 视口"矩形——曾按放大后的整张图画（800% 下每帧约 200 万格），
 * 配上 60ms 蚂蚁线动画，放大越深越卡的元凶（P1）。
 */
function drawChecker(ctx: CanvasRenderingContext2D, x: number, y: number, w: number, h: number, ox: number, oy: number) {
  const cell = 8;
  // 以画布左上角 (ox,oy) 为原点排格子（PS 口径：画布角上永远是完整的一格，平移时棋盘跟着图走）；
  // 首尾格会越出 (x,y,w,h)，必须裁回画布矩形，否则画布外侧会多出一圈棋盘，像图边缘的"非法透明条"。
  const x0 = ox + Math.floor((x - ox) / cell) * cell;
  const y0 = oy + Math.floor((y - oy) / cell) * cell;
  const i0 = Math.round((x0 - ox) / cell);
  const j0 = Math.round((y0 - oy) / cell);
  ctx.save();
  ctx.beginPath();
  ctx.rect(x, y, w, h);
  ctx.clip();
  ctx.fillStyle = "#3a3f4b";
  ctx.fillRect(x0, y0, x + w - x0, y + h - y0);
  ctx.fillStyle = "#333844";
  for (let cx = x0, i = i0; cx < x + w; cx += cell, i++) {
    for (let cy = y0, j = j0; cy < y + h; cy += cell, j++) {
      if ((i & 1) ^ (j & 1)) continue;
      ctx.fillRect(cx, cy, cell, cell);
    }
  }
  ctx.restore();
}
