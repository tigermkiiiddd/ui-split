import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { LAYER_EDITOR } from "../../config/settings";
import { useMessages } from "../../i18n/useMessages";
import type { LayerDoc } from "../../image/layerDoc";
import { composeDocCanvas } from "../../image/layerCompose";
import { thumbPointToDoc, thumbSizeOf, viewportRectOnThumb } from "./navigatorGeometry";
import type { EditorView, StageSize } from "./useEditorLoop";

const COLLAPSED_KEY = "sprite-pipeline.le-navigator-collapsed.v1";

/** 展开/收起偏好（localStorage 常驻，跨文档、跨帧重挂跟随用户）；读不到 = 展开。 */
function loadCollapsed(): boolean {
  try {
    return window.localStorage.getItem(COLLAPSED_KEY) === "1";
  } catch {
    return false;
  }
}

function saveCollapsed(v: boolean): void {
  try {
    window.localStorage.setItem(COLLAPSED_KEY, v ? "1" : "0");
  } catch {
    /* 存不下就算了：下次打开回到展开，不影响编辑 */
  }
}

/**
 * 导航器（PS Navigator）：舞台右上角常驻的整图缩略图，红框 = 当前视口。
 * 点击/拖动缩略图 = 把视图中心挪到那里；可收起成一个小标签（偏好记在 localStorage）。
 *
 * 只读文档与缓冲、只写视图中心——不持有任何权威状态。缩略图合成走 `composeDocCanvas`
 * （与导出同一份合成实现，缩小 + 宽容缺层），重绘按 `navigatorRefreshMs` 节流：
 * 笔画进行中像素版本每帧都变，不能逐帧整图合成。
 */
export function Navigator({
  doc,
  view,
  stage,
  buffers,
  masks,
  pixelVersion,
  rulerVisible,
  onCenterTo,
}: {
  doc: LayerDoc;
  view: EditorView;
  stage: StageSize;
  buffers: ReadonlyMap<string, HTMLCanvasElement>;
  masks: ReadonlyMap<string, HTMLCanvasElement>;
  /** 缓冲是原地改的，靠这个计数得知像素变了。 */
  pixelVersion: number;
  /** 标尺开着时让出顶部那条（避免盖住标尺刻度）。 */
  rulerVisible: boolean;
  /** 把视图中心挪到画布坐标 (x,y)（缩放不变）。 */
  onCenterTo: (x: number, y: number) => void;
}) {
  const m = useMessages().layerEditor;
  const [collapsed, setCollapsedState] = useState(loadCollapsed);
  const setCollapsed = useCallback((v: boolean) => {
    setCollapsedState(v);
    saveCollapsed(v);
  }, []);

  const thumb = useMemo(
    () => thumbSizeOf(doc.canvas, LAYER_EDITOR.navigatorThumbMaxPx),
    [doc.canvas.w, doc.canvas.h]
  );

  const canvasRef = useRef<HTMLCanvasElement>(null);
  const latest = useRef({ doc, buffers, masks, thumb });
  latest.current = { doc, buffers, masks, thumb };
  const timerRef = useRef<number | null>(null);
  const lastDrawRef = useRef(0);

  /** 取最新文档合成一次并贴到缩略图 canvas（HiDPI 按 2x 封顶，缩略图不需要更高）。 */
  const redraw = useCallback(() => {
    const cv = canvasRef.current;
    if (!cv) return;
    const { doc: d, buffers: b, masks: m, thumb: t } = latest.current;
    try {
      const dpr = Math.min(2, window.devicePixelRatio || 1);
      const composed = composeDocCanvas(d, b, m, undefined, { scale: t.scale * dpr, lenient: true });
      cv.width = composed.width;
      cv.height = composed.height;
      cv.getContext("2d")?.drawImage(composed, 0, 0);
    } catch {
      /* 缩略图画不出来不影响编辑：留着上一帧 */
    }
  }, []);

  // 内容变了 → 排一次节流重绘（已有排队就不再排：redraw 取的是最新 ref）。收起时不画。
  useEffect(() => {
    if (collapsed || timerRef.current !== null) return;
    const wait = Math.max(0, lastDrawRef.current + LAYER_EDITOR.navigatorRefreshMs - Date.now());
    timerRef.current = window.setTimeout(() => {
      timerRef.current = null;
      lastDrawRef.current = Date.now();
      redraw();
    }, wait);
  }, [collapsed, doc, buffers, masks, pixelVersion, thumb.w, thumb.h, redraw]);
  useEffect(
    () => () => {
      if (timerRef.current !== null) window.clearTimeout(timerRef.current);
      timerRef.current = null;
    },
    []
  );

  const draggingRef = useRef(false);
  const centerFromPointer = (e: React.PointerEvent<HTMLDivElement>) => {
    const r = e.currentTarget.getBoundingClientRect();
    const p = thumbPointToDoc(e.clientX - r.left, e.clientY - r.top, thumb, doc.canvas);
    onCenterTo(p.x, p.y);
  };

  const vp = viewportRectOnThumb(view, stage, thumb);

  return (
    <div className={`le-nav${rulerVisible ? " with-ruler" : ""}${collapsed ? " collapsed" : ""}`}>
      <button
        type="button"
        className="le-nav-head"
        title={collapsed ? m.navigator.expand : m.navigator.collapse}
        aria-expanded={!collapsed}
        onClick={() => setCollapsed(!collapsed)}
      >
        <span className="le-nav-title">{m.navigator.title}</span>
        {!collapsed && <span className="le-nav-zoom">{Math.round(view.zoom * 100)}%</span>}
        <span className="le-nav-chevron" aria-hidden="true">
          {collapsed ? "▾" : "▴"}
        </span>
      </button>
      {!collapsed && (
        <div
          className="le-nav-body"
          style={{ width: thumb.w, height: thumb.h }}
          title={m.navigator.dragHint}
          onPointerDown={(e) => {
            if (e.button !== 0) return;
            draggingRef.current = true;
            e.currentTarget.setPointerCapture(e.pointerId);
            centerFromPointer(e);
          }}
          onPointerMove={(e) => {
            if (draggingRef.current) centerFromPointer(e);
          }}
          onPointerUp={() => {
            draggingRef.current = false;
          }}
          onPointerCancel={() => {
            draggingRef.current = false;
          }}
        >
          <canvas ref={canvasRef} className="le-nav-canvas" style={{ width: thumb.w, height: thumb.h }} />
          <div
            className="le-nav-viewport"
            style={{ left: vp.x, top: vp.y, width: vp.w, height: vp.h }}
          />
        </div>
      )}
    </div>
  );
}
