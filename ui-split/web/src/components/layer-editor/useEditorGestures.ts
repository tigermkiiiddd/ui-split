import { useCallback, useEffect, useMemo, useRef, useState, type Dispatch, type SetStateAction } from "react";
import { LAYER_EDITOR } from "../../config/settings";
import { msg } from "../../i18n/messages";
import { hitTestRectHandle, resizeRectByHandle, type CropHandle } from "../../image/crop";
import { layerById, updateLayer } from "../../image/layerDoc";
import {
  canvasSnapTargets,
  mergeSnapTargets,
  normalizeDragRect,
  rectEmpty,
  roundRectInts,
  snapEdgesForHandle,
  snapPointToTargets,
  snapRectToGuides,
  type Rect,
} from "../../image/layerPixels";
import {
  clampGuidePos,
  guideHitScreen,
  guideTargetsOf,
  newGuideId,
  type Guide,
} from "../../image/guides";
import { snapPointToGrid, type PixelGrid } from "../../image/pencil";
import {
  combineSelection,
  ellipseToMask,
  selectionBoundsOf,
  type EditorSelection,
  type SelectionOp,
} from "../../image/selection";
import type { ResampleMode } from "../../image/resample";
import { textLayerShiftPatch } from "../../image/textEffects";
import type { GuideFeedback } from "./LayerStage";
import {
  pickDragTarget,
  routePointerDown,
  screenToDoc,
  selectionHits,
  zoomViewAt,
  type EditorLoop,
  type EditorTool,
  type EditorView,
  type FloatState,
  type StageSize,
} from "./useEditorLoop";
import { useMoveSnap } from "./useMoveSnap";

/**
 * 选区工具的修饰键 → 组合方式（Photoshop 口径，矩形 / 椭圆共用）：
 * Shift = 加选，Alt = 减选，Shift+Alt = 交叉，都不按 = 替换。
 */
export function selectionOpOf(shift: boolean, alt: boolean): SelectionOp {
  if (shift && alt) return "intersect";
  if (shift) return "add";
  if (alt) return "subtract";
  return "replace";
}

/**
 * 手势状态机的全部手势（`useRef` 泛型上的内联联合类型原样迁出；
 * 唯一的类型级替换：pan 的 `view: typeof view` 换成同类型的 `EditorView`——LayerEditor 里
 * `view` 就是 `loop.view: EditorView`，类型恒等）。Esc 取消拖动经本文件的 `cancelGesture` 统一还原，
 * 键盘层不碰手势内部状态。
 */
export type EditorGesture =
  | { kind: "pan"; sx: number; sy: number; view: EditorView }
  /** 选框：拖一个外接框，松手按形状（矩形 / 椭圆）与组合方式（替换 / 加 / 减 / 交叉）落成选区 */
  | { kind: "marquee"; shape: "rect" | "ellipse"; op: SelectionOp; x0: number; y0: number; x1: number; y1: number }
  /** 挪选区框：蚂蚁线动，像素不动（框选工具在选区内部拖） */
  | { kind: "selMove"; grabDx: number; grabDy: number; orig: Rect }
  | { kind: "floatMove"; startX: number; startY: number; orig: Rect }
  | { kind: "floatScale"; handle: CropHandle; startX: number; startY: number; orig: Rect }
  | { kind: "layerMove"; layerId: string; startX: number; startY: number; origX: number; origY: number }
  /** 参考线手势：从标尺拖出新建（axis 是线方向）；raw = 未夹取的画布坐标（松手越界判定用） */
  | { kind: "guideCreate"; axis: "h" | "v"; raw: number }
  /**
   * 参考线拖动改位（Alt 换向已在按下时生效）；松手拖出画布/拖回标尺 = 删除（PS 口径）。
   * origAxis/origPos = 按下前那条线的线向与位置（Esc 取消时还原用）。
   */
  | { kind: "guideMove"; id: string; axis: "h" | "v"; raw: number; origAxis: "h" | "v"; origPos: number };

/**
 * LayerEditor 的手势执行器（原「视图手势」「画布吸附」「手势状态机」三段 + stageXY/toDoc 坐标
 * 便捷闭包 + guideFeedback/guideCursor/snapGuides 视图态，容器组合器——刀④，
 * docs/specs/2026-10-25-layer-editor-container-refactor.md §3.3）。
 *
 * 只搬不改：分支顺序、坐标换算、preventDefault、notice 文案逐字节一致；useCallback/useMemo
 * 依赖数组逐项一致（吸附换算全是闭包敏感位，漏一项 = 旧值事故）。`routePointerDown` 纯函数与
 * `pointerRouting.test.ts` 是本 hook 按下路由的安全网。
 *
 * 工具只剩三组（移动 / 选区 / 文字）：绘图、取色、整层变换（缩放/斜切）、套索/多边形/魔棒
 * 这些手势分支已随工具一起删除，不留死分支。
 */
export function useEditorGestures({
  engine: { loop, stage, stageRef },
  toolState: { tool },
  grid,
  guides: { guides, setGuides, guidesVisible, rulerVisible },
  selection: { soft },
  params: { tileMode, resample },
  session: { spaceDown, setSpaceDown, setNotice },
  text: { onTextPlace },
}: {
  /** 引擎与舞台：loop（文档/选区/浮动块/像素动作的引擎面，view/setView 也从它解构）+ 舞台尺寸 + 舞台根元素 ref（滚轮监听、标尺判定、client→舞台坐标换算） */
  engine: { loop: EditorLoop; stage: StageSize; stageRef: React.RefObject<HTMLDivElement | null> };
  /** 当前工具 */
  toolState: { tool: EditorTool };
  /** 网格吸附（格距/开关/偏移）：点吸附、参考线落位共用 */
  grid: PixelGrid;
  /** 用户参考线与标尺：数据 + 写入口（容器 setGuides 已带标脏）+ 两个显隐开关 */
  guides: {
    guides: Guide[];
    setGuides: Dispatch<SetStateAction<Guide[]>>;
    guidesVisible: boolean;
    rulerVisible: boolean;
  };
  /** 椭圆选框的边缘口径：硬切（二值）| 柔化（带过渡 alpha 的掩码） */
  selection: { soft: boolean };
  /** 工具参数与模式：平铺模式锁、浮动块落定的重采样模式 */
  params: { tileMode: boolean; resample: ResampleMode };
  /** 文字工具（T）：画布上点一下 = 在该处新建文字图层（后端渲染位图），由 LayerEditor 提供落点处理。 */
  text: { onTextPlace: (docX: number, docY: number) => void };
  /** 容器通道：空格平移弹簧（keydown 在键盘层置位，这里收 keyup 复位）+ 提示条 */
  session: {
    spaceDown: boolean;
    setSpaceDown: Dispatch<SetStateAction<boolean>>;
    setNotice: Dispatch<SetStateAction<string | null>>;
  };
}) {
  const { doc, view, setView } = loop;

  /** 参考线拖拽反馈（新建虚线 + 读数标签；纯视图态）。 */
  const [guideFeedback, setGuideFeedback] = useState<GuideFeedback | null>(null);
  /** 参考线/标尺悬停光标覆盖（col-resize 等；null = 按 CSS 类走）。 */
  const [guideCursor, setGuideCursor] = useState<string | null>(null);

  /** 指针 client 坐标 → 舞台屏幕坐标（标尺条判定/参考线命中都用它）。 */
  const stageXY = useCallback((clientX: number, clientY: number) => {
    const el = stageRef.current;
    if (!el) return { x: 0, y: 0 };
    const r = el.getBoundingClientRect();
    return { x: clientX - r.left, y: clientY - r.top };
  }, []);

  const toDoc = useCallback(
    (clientX: number, clientY: number) => {
      const s = stageXY(clientX, clientY);
      return screenToDoc(view, stage, s.x, s.y);
    },
    [stageXY, view, stage]
  );

  /* ===== 视图手势 ===== */

  const onWheel = useCallback(
    (e: WheelEvent) => {
      const el = stageRef.current;
      if (!el) return;
      e.preventDefault();
      const r = el.getBoundingClientRect();
      const factor = e.deltaY < 0 ? 1.12 : 1 / 1.12;
      setView((v) => zoomViewAt(v, stage, e.clientX - r.left, e.clientY - r.top, v.zoom * factor));
    },
    [stage, setView]
  );

  useEffect(() => {
    const el = stageRef.current;
    if (!el) return;
    el.addEventListener("wheel", onWheel, { passive: false });
    return () => el.removeEventListener("wheel", onWheel);
  }, [onWheel]);

  // 空格 = 临时平移。键盘处理统一在主 keydown（捕获）里，这里只收 keyup 复位。
  useEffect(() => {
    const up = (e: KeyboardEvent) => {
      if (e.code === "Space") setSpaceDown(false);
    };
    window.addEventListener("keyup", up);
    return () => window.removeEventListener("keyup", up);
  }, []);

  /* ===== 画布吸附 ===== */

  /** 当前命中的参考线（画布坐标），画在画布上让用户看到"吸到哪条线了" */
  const [snapGuides, setSnapGuides] = useState<{ x: number[]; y: number[] }>({ x: [], y: [] });

  /**
   * 用户参考线的吸附目标表。**隐藏的参考线不吸附**（PS 同口径：显隐开关同时管可见与参与吸附）。
   */
  const activeGuideTargets = useMemo(
    () => (guidesVisible ? guideTargetsOf(guides) : { x: [] as number[], y: [] as number[] }),
    [guidesVisible, guides]
  );

  /**
   * 把矩形吸附到画布边缘/中线/其它参考线（含用户参考线）。
   *
   * 三件事收在这里，别散到各个手势分支：
   * 1. **容差换算**：`settings.layerEditor.snapScreenPx` 是屏幕像素，除以当前缩放得画布空间容差
   *    （与裁剪同口径——放大后吸附手感不变）；缩小到很小时容差自动放大，不会"吸不到"。
   * 2. 调用纯函数 `snapRectToGuides`（几何与测试都在 image/layerPixels.ts）。
   * 3. 记下命中的参考线供渲染层画出来；没命中就清空。
   */
  const snapToCanvas = useCallback(
    (rect: Rect, handle?: "nw" | "n" | "ne" | "e" | "se" | "s" | "sw" | "w" | "move") => {
      const canvas = loop.docNow().canvas;
      const tol = LAYER_EDITOR.snapScreenPx / Math.max(0.01, view.zoom);
      const edges = handle ? snapEdgesForHandle(handle) : undefined;
      const targets = mergeSnapTargets(canvasSnapTargets(canvas), activeGuideTargets);
      const result = snapRectToGuides(rect, targets, tol, edges);
      setSnapGuides({ x: result.guidesX, y: result.guidesY });
      return result;
    },
    [loop, view.zoom, activeGuideTargets]
  );

  /** **移动**的吸附（整层/浮动块共用；空像素不算边，口径见 useMoveSnap）。 */
  const moveSnap = useMoveSnap(loop, view.zoom, grid, (g) => setSnapGuides(g), guidesVisible ? guides : []);

  const clearSnapGuides = useCallback(() => {
    setSnapGuides((prev) => (prev.x.length || prev.y.length ? { x: [], y: [] } : prev));
  }, []);

  /**
   * "点"手势（拉选区起点）的吸附：用户参考线优先，没命中参考线的轴才轮到网格——
   * 与矩形吸附（useMoveSnap/snapToCanvas）同一优先级口径。参考线吸附不设开关：
   * 它跟画布边/图层边一样是"眼前亮着的目标"，隐藏（Ctrl+;）即整个不参与。
   */
  const snapPointAll = useCallback(
    (p: { x: number; y: number }) => {
      const tol = LAYER_EDITOR.snapScreenPx / Math.max(0.01, view.zoom);
      const g = snapPointToTargets(p, activeGuideTargets, tol);
      const gp = snapPointToGrid(p, grid);
      return { x: g.hitX ? g.x : gp.x, y: g.hitY ? g.y : gp.y };
    },
    [view.zoom, activeGuideTargets, grid]
  );

  /** 参考线落位：网格吸附开着就吸到最近格线（只吸本轴），再夹进画布。新建/拖动/松手共用。 */
  const guidePosOf = useCallback(
    (axis: "h" | "v", raw: number) => {
      const s = snapPointToGrid({ x: raw, y: raw }, grid);
      return clampGuidePos(axis, axis === "h" ? s.y : s.x, doc.canvas);
    },
    [grid, doc.canvas]
  );

  /* ===== 手势状态机 ===== */

  /** 手势状态机 ref（EditorGesture 联合类型定义在本文件顶部，键盘层经返回值共享它）。 */
  const gesture = useRef<EditorGesture | null>(null);

  const capture = (el: HTMLElement, pointerId: number) => {
    try {
      el.setPointerCapture(pointerId);
    } catch {
      /* 捕获不可用不影响手势 */
    }
  };

  /**
   * 选区落定的公共入口（矩形 / 椭圆共用）：新形状按 op 与现有选区组合后写回。
   * 组合后一个像素都不剩 = 取消选区（加/减选清空的口径一致）。
   */
  const applySelectionPatch = (patch: EditorSelection, op: SelectionOp) => {
    const d0 = loop.docNow();
    const next = combineSelection(loop.selection, patch, op, d0.canvas.w, d0.canvas.h);
    if (next.kind === "rect") {
      loop.setSelection(next.rect);
    } else if (!selectionBoundsOf(next)) {
      loop.setSelectionMask(null);
    } else {
      loop.setSelectionMask(next.mask);
    }
  };

  /**
   * 按下 = 查路由表（`routePointerDown`，纯函数、有单测）。
   * 这里只负责把表里的意图翻译成手势状态——**别在这里写工具分支**，
   * 工具的分工一旦散进 if 链就会被改坏（上次"两个工具一个样"就是这么来的）。
   */
  const onPointerDown = (e: React.PointerEvent<HTMLDivElement>) => {
    if (e.button === 1 || spaceDown) {
      gesture.current = { kind: "pan", sx: e.clientX, sy: e.clientY, view };
      capture(e.currentTarget, e.pointerId);
      e.preventDefault();
      return;
    }
    if (e.button !== 0) return;
    capture(e.currentTarget, e.pointerId);
    const p = toDoc(e.clientX, e.clientY);

    // ===== 参考线手势（PS 口径，优先于一切工具）=====
    // 从标尺拖出 = 新建（上标尺拉横线、左标尺拉竖线）；抓住已有线 = 改位（Alt+按 = 换向）。
    // 标尺条只是盖在舞台边上的视觉层，事件都落在舞台根上，这里按屏幕位置路由。
    const sxy = stageXY(e.clientX, e.clientY);
    const rulerPx = LAYER_EDITOR.rulerSizePx;
    if (rulerVisible && sxy.y <= rulerPx) {
      gesture.current = { kind: "guideCreate", axis: "h", raw: p.y };
      setGuideFeedback({ kind: "create", axis: "h", pos: clampGuidePos("h", p.y, doc.canvas), sx: sxy.x, sy: sxy.y });
      return;
    }
    if (rulerVisible && sxy.x <= rulerPx) {
      gesture.current = { kind: "guideCreate", axis: "v", raw: p.x };
      setGuideFeedback({ kind: "create", axis: "v", pos: clampGuidePos("v", p.x, doc.canvas), sx: sxy.x, sy: sxy.y });
      return;
    }
    if (guidesVisible && guides.length > 0) {
      const hit = guideHitScreen(guides, view, stage, sxy.x, sxy.y, LAYER_EDITOR.guideHitPx);
      if (hit) {
        const axis = e.altKey ? (hit.axis === "v" ? "h" : "v") : hit.axis;
        const raw = axis === "h" ? p.y : p.x;
        const pos = clampGuidePos(axis, raw, doc.canvas);
        if (axis !== hit.axis) {
          setGuides((prev) => prev.map((x) => (x.id === hit.id ? { ...x, axis, pos } : x)));
        } else {
          setGuides((prev) => prev.map((x) => (x.id === hit.id ? { ...x, pos } : x)));
        }
        gesture.current = { kind: "guideMove", id: hit.id, axis, raw, origAxis: hit.axis, origPos: hit.pos };
        setGuideFeedback({ kind: "move", axis, pos, sx: sxy.x, sy: sxy.y });
        return;
      }
    }

    // ===== 文字工具（T）：画布上点一下 = 在该处新建文字图层（点击即建，不做拖框——属性在面板调）=====
    if (tool === "text") {
      onTextPlace(p.x, p.y);
      return;
    }

    const handleSize = LAYER_EDITOR.handleSizePx / view.zoom;
    const sel = loop.selection;

    const floatHit = loop.float ? hitTestRectHandle(loop.float.dest, p.x, p.y, handleSize) : null;
    // 拖动目标：**选中层优先**（PS 口径），选中层不在按点下才取最上面的层
    const hit = pickDragTarget(doc, doc.selectedId, p.x, p.y);

    const intent = routePointerDown({
      tool,
      hasFloat: !!loop.float,
      floatHit,
      selection: sel,
      // 掩码选区的"框"不可拖（椭圆产物），框选工具对它一律拉新框
      inSelection: !!sel && sel.kind === "rect" && selectionHits(sel, p.x, p.y),
      hitLayerId: hit?.id ?? null,
      alt: e.altKey,
      shift: e.shiftKey,
      // 平铺模式锁：选区/搬层/浮动块这些两级坐标动作与平铺预览冲突，一律拒
      tileLock: tileMode,
    });

    switch (intent.kind) {
      case "pan":
        return;

      case "commitFloat":
        loop.commitFloat(resample);
        return;

      case "floatScale":
        gesture.current = { kind: "floatScale", handle: intent.handle, startX: p.x, startY: p.y, orig: { ...(loop.float as FloatState).dest } };
        return;

      case "floatMove":
        moveSnap.begin({ float: true });
        gesture.current = { kind: "floatMove", startX: p.x, startY: p.y, orig: { ...(loop.float as FloatState).dest } };
        return;

      case "layerMove": {
        const l = layerById(doc, intent.layerId);
        if (!l) return;
        loop.applyDoc((d) => ({ ...d, selectedId: l.id }));
        loop.beginDocGesture();
        moveSnap.begin({ layerId: l.id });
        gesture.current = { kind: "layerMove", layerId: l.id, startX: p.x, startY: p.y, origX: l.x, origY: l.y };
        return;
      }

      case "liftPixels": {
        const err = loop.liftSelection(intent.copy);
        if (err) {
          setNotice(err);
          return;
        }
        // 拖动起点 = 浮动块**真实落点**，不是选区框：选区可以越出图层/带小数，抠起时被
        // 夹进缓冲并向外取整，落点与选区框尺寸不一致——拿选区框当起点，第一次 move 就把
        // 浮动块 w/h 改写成选区框的 w/h（贴边搬运时表现为"被非法缩放"）。
        const lifted = loop.floatNow();
        if (!lifted) return;
        moveSnap.begin({ float: true });
        gesture.current = { kind: "floatMove", startX: p.x, startY: p.y, orig: { ...lifted.dest } };
        return;
      }

      case "moveSelection": {
        const frame = selectionBoundsOf(sel);
        if (!frame) return;
        gesture.current = {
          kind: "selMove",
          grabDx: p.x - frame.x,
          grabDy: p.y - frame.y,
          orig: { ...frame },
        };
        return;
      }

      case "newSelection": {
        // 拉框起点也吸参考线/格线（前者优先）：框出来的选区天生对齐
        const s = snapPointAll(p);
        gesture.current = {
          kind: "marquee",
          shape: tool === "ellipse" ? "ellipse" : "rect",
          // 组合方式在按下那一刻定（PS 口径）：拖动中途松开修饰键不改变这次是加选还是减选
          op: selectionOpOf(e.shiftKey, e.altKey),
          x0: s.x,
          y0: s.y,
          x1: s.x,
          y1: s.y,
        };
        loop.setMarquee({ x: s.x, y: s.y, w: 0, h: 0 });
        return;
      }

      case "none":
        // 移动工具点在没有图层的位置：不做任何事（拉选区是框选工具的活）
        setNotice(tileMode ? msg().layerEditor.gestures.tileModeBlocked : msg().layerEditor.gestures.noLayerHere);
        return;
    }
  };

  const onPointerMove = (e: React.PointerEvent<HTMLDivElement>) => {
    const g = gesture.current;
    if (!g) {
      // 无手势：参考线/标尺的悬停光标（抓住线 = 调整光标；标尺上 = 普通箭头）。值不变不 setState，防拖累渲染。
      const s = stageXY(e.clientX, e.clientY);
      const rulerPx = LAYER_EDITOR.rulerSizePx;
      let cur: string | null = null;
      if (rulerVisible && (s.y <= rulerPx || s.x <= rulerPx)) {
        cur = "default";
      } else if (guidesVisible && guides.length > 0) {
        const hit = guideHitScreen(guides, view, stage, s.x, s.y, LAYER_EDITOR.guideHitPx);
        if (hit) cur = hit.axis === "v" ? "col-resize" : "row-resize";
      }
      setGuideCursor((prev) => (prev === cur ? prev : cur));
      return;
    }
    if (g.kind === "pan") {
      const dx = (e.clientX - g.sx) / g.view.zoom;
      const dy = (e.clientY - g.sy) / g.view.zoom;
      setView({ cx: g.view.cx - dx, cy: g.view.cy - dy, zoom: g.view.zoom });
      return;
    }
    const p = toDoc(e.clientX, e.clientY);

    if (g.kind === "guideCreate" || g.kind === "guideMove") {
      // 线位实时跟手（网格吸附开着就吸格线，已夹进画布）；raw 留给松手时的越界判定（拖出画布 = 删除/放弃）。
      const s = stageXY(e.clientX, e.clientY);
      const raw = g.axis === "h" ? p.y : p.x;
      g.raw = raw;
      const pos = guidePosOf(g.axis, raw);
      if (g.kind === "guideMove") {
        setGuides((prev) => prev.map((x) => (x.id === g.id ? { ...x, pos } : x)));
      }
      setGuideFeedback({ kind: g.kind === "guideCreate" ? "create" : "move", axis: g.axis, pos, sx: s.x, sy: s.y });
      return;
    }

    if (g.kind === "marquee") {
      const s = snapPointAll(p);
      g.x1 = s.x;
      g.y1 = s.y;
      loop.setMarquee(normalizeDragRect(g.x0, g.y0, g.x1, g.y1));
      return;
    }

    if (g.kind === "selMove") {
      // 挪选区框：只动蚂蚁线，像素一个都不碰（框选工具的职责边界）；参考线优先、网格兜底
      const nx = Math.round(p.x - g.grabDx);
      const ny = Math.round(p.y - g.grabDy);
      const snapped = snapPointAll({ x: nx, y: ny });
      loop.setSelection({ ...g.orig, x: Math.round(snapped.x), y: Math.round(snapped.y) });
      return;
    }

    if (g.kind === "floatMove") {
      const nx = Math.round(g.orig.x + (p.x - g.startX));
      const ny = Math.round(g.orig.y + (p.y - g.startY));
      // 浮动块也吸附（画布 + 其它图层；自己所在的层不当参考）
      loop.setFloatDest(moveSnap.snap({ x: nx, y: ny, w: g.orig.w, h: g.orig.h }));
      return;
    }

    if (g.kind === "floatScale") {
      // 手柄几何单源在 image/crop.ts（与裁剪共用）：对角固定、可翻转、有最小尺寸。
      // 按住 Shift = 等比缩放（保持当前宽高比），拖动途中按/松即时切换。
      const aspect = e.shiftKey ? { w: g.orig.w, h: g.orig.h } : null;
      const next = roundRectInts(resizeRectByHandle(g.orig, g.handle, p.x - g.startX, p.y - g.startY, aspect, LAYER_EDITOR.minLayerSizePx));
      // 缩放吸附：只吸被拖的那条边（中线不抢，否则手感"甩不掉"）；等比时禁吸，免得破坏比例
      const snapped = aspect ? { rect: next } : snapToCanvas(next, g.handle);
      loop.setFloatDest(snapped.rect);
      return;
    }

    if (g.kind === "layerMove") {
      const l = loop.docNow().layers.find((x) => x.id === g.layerId);
      const w = l?.w ?? 1;
      const h = l?.h ?? 1;
      // 位置必须取整：层框是整数画布像素，小数坐标会让层相对网格/其它层漂半个像素以内的任意量
      const raw = { x: Math.round(g.origX + (p.x - g.startX)), y: Math.round(g.origY + (p.y - g.startY)), w, h };
      const moved = moveSnap.snap(raw);
      // 文字层：文字框随层平移（框是层的一部分；否则下次改参会把文字拽回旧框）。
      const textPatch = textLayerShiftPatch(l, moved.x - (l?.x ?? moved.x), moved.y - (l?.y ?? moved.y));
      loop.applyDoc((d) => updateLayer(d, g.layerId, { x: moved.x, y: moved.y, ...textPatch }));
      return;
    }
  };

  /**
   * 参考线手势的松手判定：指针是否落在标尺条上（拖回标尺 = 删除，PS 口径）。
   * 只认 pointerup 的坐标——丢失捕获（onLostPointerCapture）的坐标不可靠，不能拿来删东西。
   */
  const releasedOverRuler = (e: React.PointerEvent<HTMLDivElement> | undefined, axis: "h" | "v"): boolean => {
    if (!e || e.type !== "pointerup" || !rulerVisible) return false;
    const s = stageXY(e.clientX, e.clientY);
    return axis === "h" ? s.y <= LAYER_EDITOR.rulerSizePx : s.x <= LAYER_EDITOR.rulerSizePx;
  };

  /**
   * 放弃正在进行的拖动手势，还原到按下之前（Esc 用）。没有手势在进行 = false（Esc 落到后面的链路）。
   * 指针仍按着也没关系：gesture 清空后，后续 move 走悬停分支、up 直接返回。
   * 文档类手势走 cancelDocGesture（还原到 beginDocGesture 时的文档，不进历史）。
   */
  const cancelGesture = (): boolean => {
    const g = gesture.current;
    if (!g) return false;
    gesture.current = null;
    clearSnapGuides();
    switch (g.kind) {
      case "pan":
        setView(g.view);
        break;
      case "marquee":
        loop.setMarquee(null);
        break;
      case "selMove":
        loop.setSelection(g.orig);
        break;
      case "floatMove":
      case "floatScale":
        loop.setFloatDest(g.orig);
        break;
      case "layerMove":
        loop.cancelDocGesture();
        break;
      case "guideCreate":
        setGuideFeedback(null);
        break;
      case "guideMove":
        setGuides((prev) => prev.map((x) => (x.id === g.id ? { ...x, axis: g.origAxis, pos: g.origPos } : x)));
        setGuideFeedback(null);
        break;
    }
    return true;
  };

  const finishGesture = (e?: React.PointerEvent<HTMLDivElement>) => {
    const g = gesture.current;
    if (!g) return;
    gesture.current = null;
    clearSnapGuides(); // 松手即撤参考线（它只说明"拖动时吸到了哪"，不是常驻标注）

    if (g.kind === "guideCreate") {
      setGuideFeedback(null);
      // 松手在画布范围内才落线；拖回标尺 = 放弃（PS 口径）
      const bound = g.axis === "h" ? doc.canvas.h : doc.canvas.w;
      if (g.raw >= 0 && g.raw <= bound && !releasedOverRuler(e, g.axis)) {
        setGuides((prev) => [...prev, { id: newGuideId(), axis: g.axis, pos: guidePosOf(g.axis, g.raw) }]);
      }
      return;
    }

    if (g.kind === "guideMove") {
      setGuideFeedback(null);
      // 拖出画布范围、或拖回标尺条上 = 删除（PS 口径）
      const bound = g.axis === "h" ? doc.canvas.h : doc.canvas.w;
      if (g.raw < 0 || g.raw > bound || releasedOverRuler(e, g.axis)) {
        setGuides((prev) => prev.filter((x) => x.id !== g.id));
      }
      return;
    }

    if (g.kind === "marquee") {
      loop.setMarquee(null);
      const r = normalizeDragRect(g.x0, g.y0, g.x1, g.y1);
      if (rectEmpty(r) || (r.w < 2 && r.h < 2)) {
        // 单击 = 取消选区（PS 同款）；加选/减选时的误点不该把已有选区清掉
        if (g.op === "replace") loop.setSelection(null);
        return;
      }
      // 选框只产生选区，**绝不改当前图层**：作用对象永远是图层面板里选中的那层
      const d0 = loop.docNow();
      applySelectionPatch(
        g.shape === "ellipse"
          ? { kind: "mask", mask: ellipseToMask(r, d0.canvas.w, d0.canvas.h, { aa: soft }) }
          : { kind: "rect", rect: r },
        g.op
      );
      return;
    }

    if (g.kind === "selMove") return; // 挪框不产生别的副作用

    if (g.kind === "floatMove" || g.kind === "floatScale") {
      // 浮动块保持浮动，等用户按 Enter 或点空白落定（PS 同款：变换期间可继续调）
      return;
    }

    if (g.kind === "layerMove") {
      const current = loop.docNow();
      const l = current.layers.find((x) => x.id === g.layerId);
      if (l) {
        loop.applyDoc((d) =>
          updateLayer(d, g.layerId, {
            x: Math.round(l.x),
            y: Math.round(l.y),
            w: Math.max(1, Math.round(l.w)),
            h: Math.max(1, Math.round(l.h)),
          })
        );
      }
      loop.endDocGesture();
    }
  };

  return {
    /** LayerStage 指针三件（按下路由 / 拖动分支链 / 松手收尾）。 */
    onPointerDown,
    onPointerMove,
    onPointerUp: finishGesture,
    /** LayerStage 视图态：吸附指示线 / 参考线拖拽反馈 / 悬停光标覆盖。 */
    snapGuides,
    guideFeedback,
    guideCursor,
    /** 画布会话 refs 与收口动作：键盘层（Esc）与容器 requestClose 共用。 */
    gesture,
    /** Esc：放弃进行中的拖动手势（有手势返回 true，无手势返回 false）。 */
    cancelGesture,
  };
}
