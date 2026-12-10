import { useEffect, useRef, useState, type PointerEvent as ReactPointerEvent, type RefObject } from "react";
import { LAYER_EDITOR } from "../../../config/settings";
import { moveLayerToIndex, type LayerDoc } from "../../../image/layerDoc";
import {
  displayIdsOf,
  rowIndexAtY,
  rowsBetween,
  setLayersVisible,
  slotAtY,
  targetIndexOfSlot,
  toggleSolo,
  type DocEdit,
  type SoloMemo,
} from "./layerListModel";

/**
 * 图层列表的指针手势（只管手势，不画任何东西）：
 * - 按住行拖动超过阈值 = 排序：画插入线，松手把层挪过去（一条撤销）；Esc 或拖出列表松手 = 取消；
 * - 按住眼睛上下拖 = 连续开关：按下时定目标状态，划过的行都设成它；
 * - Alt+点眼睛 = 独显 / 恢复独显。
 * 眼睛（显隐）是无损视图标记：不进撤销栈，每次改动即时落草稿（docEdit.view），撤销画笔时不会把它拨回。
 *
 * 手势起点在列表容器的 pointerdown（按 data-layer-id / data-role 认出目标），
 * 之后的 move / up / Esc 挂在 window 上——指针拖出面板也不丢手势。排序超过阈值后再 setPointerCapture，
 * 之前不抓：抓了之后「没拖动的普通点击」会被重定向到容器，缩略图点击和双击改名就失效了。
 * 不用 HTML5 drag-and-drop：它的拖影和落点都不由我们控制，画不出行间的插入线。
 */

/** 排序中的视觉状态：被拖的层 id + 插入缝（null = 指针已拖出列表，松手将取消）。 */
export interface DragView {
  id: string;
  slot: number | null;
}

type Gesture =
  | { kind: "eye"; target: boolean; lastRow: number }
  | { kind: "press"; id: string; startY: number; pointerId: number }
  | { kind: "sort"; id: string; pointerId: number; slot: number | null };

interface Latest {
  doc: LayerDoc;
  docEdit: DocEdit;
  onSelect: (id: string) => void;
  /** 有手势进行中（或弹层开着）：容器据此让编辑器的快捷键让路 */
  onInteractionChange: (active: boolean) => void;
}

function createController(
  latest: RefObject<Latest>,
  listRef: RefObject<HTMLDivElement | null>,
  setDragView: (v: DragView | null) => void
) {
  const rowH = LAYER_EDITOR.layerRowHeightPx;
  let gesture: Gesture | null = null;
  let soloMemo: SoloMemo | null = null;
  let attached = false;

  const offsetY = (clientY: number) => {
    const el = listRef.current;
    return el ? clientY - el.getBoundingClientRect().top + el.scrollTop : 0;
  };
  const isInsideList = (x: number, y: number) => {
    const el = listRef.current;
    if (!el) return false;
    const r = el.getBoundingClientRect();
    return x >= r.left && x <= r.right && y >= r.top && y <= r.bottom;
  };

  const capture = (pointerId: number) => {
    try {
      listRef.current?.setPointerCapture(pointerId);
    } catch {
      /* 测试环境或旧浏览器可能不支持：手势仍靠 window 监听继续，只是指针出窗口时可能丢事件 */
    }
  };
  const release = (pointerId: number) => {
    try {
      listRef.current?.releasePointerCapture(pointerId);
    } catch {
      /* 捕获本就没建立成功时释放会抛，忽略 */
    }
  };

  /** 结束当前手势。commit=false 表示取消（排序不落地；眼睛拖扫已经改过的照样收口成一条撤销）。 */
  function finish(commit: boolean) {
    const g = gesture;
    gesture = null;
    detach();
    if (!g) return;
    if (g.kind === "eye") {
      // 眼睛拖扫是无损视图改动：每格已经即时落草稿，收口时没有撤销记录要合成
      latest.current.onInteractionChange(false);
    } else if (g.kind === "sort") {
      release(g.pointerId);
      setDragView(null);
      latest.current.onInteractionChange(false);
      if (commit && g.slot !== null) {
        const { id, slot } = g;
        latest.current.docEdit.commit((d) => {
          const from = d.layers.findIndex((l) => l.id === id);
          if (from < 0) return d;
          return moveLayerToIndex(d, id, targetIndexOfSlot(slot, d.layers.length, from));
        });
      }
    }
  }

  function onMove(e: PointerEvent) {
    const g = gesture;
    if (!g) return;
    const { doc, docEdit, onInteractionChange } = latest.current;
    if (g.kind === "eye") {
      const ids = displayIdsOf(doc);
      const row = rowIndexAtY(offsetY(e.clientY), rowH, ids.length);
      if (row === g.lastRow) return;
      const sweep = rowsBetween(g.lastRow, row).map((i) => ids[i]);
      g.lastRow = row;
      docEdit.view((d) => setLayersVisible(d, sweep, g.target));
      return;
    }
    if (g.kind === "press") {
      if (Math.abs(e.clientY - g.startY) < LAYER_EDITOR.layerSortThresholdPx) return;
      const sort: Gesture = { kind: "sort", id: g.id, pointerId: g.pointerId, slot: null };
      gesture = sort;
      capture(g.pointerId);
      onInteractionChange(true);
    }
    const s = gesture;
    if (!s || s.kind !== "sort") return;
    s.slot = isInsideList(e.clientX, e.clientY)
      ? slotAtY(offsetY(e.clientY), rowH, displayIdsOf(doc).length)
      : null;
    setDragView({ id: s.id, slot: s.slot });
  }

  function onUp() {
    finish(true);
  }
  function onCancel() {
    finish(false);
  }
  function onKey(e: KeyboardEvent) {
    // 只有排序进行中才吞 Esc（取消这次拖动）；还没开始拖的按下、眼睛拖扫都不拦
    if (e.key !== "Escape" || gesture?.kind !== "sort") return;
    e.preventDefault();
    finish(false);
  }

  function attach() {
    if (attached) return;
    attached = true;
    window.addEventListener("pointermove", onMove);
    window.addEventListener("pointerup", onUp);
    window.addEventListener("pointercancel", onCancel);
    window.addEventListener("keydown", onKey, true);
  }
  function detach() {
    if (!attached) return;
    attached = false;
    window.removeEventListener("pointermove", onMove);
    window.removeEventListener("pointerup", onUp);
    window.removeEventListener("pointercancel", onCancel);
    window.removeEventListener("keydown", onKey, true);
  }

  function onPointerDown(e: ReactPointerEvent<HTMLDivElement>) {
    if (e.button !== 0) return;
    const target = e.target as HTMLElement;
    // 改名输入框里按下是在放光标，不起任何手势
    if (target.closest("input")) return;
    // 蒙版启停小开关：它自己 onClick 切换，按下不选层、不起排序
    if (target.closest('[data-role="mask-toggle"]')) return;
    const rowEl = target.closest<HTMLElement>("[data-layer-id]");
    const id = rowEl?.dataset.layerId;
    if (!id) return;
    if (gesture) finish(false);
    const { doc, docEdit, onSelect, onInteractionChange } = latest.current;

    if (target.closest('[data-role="eye"]')) {
      const layer = doc.layers.find((l) => l.id === id);
      if (!layer) return;
      if (e.altKey) {
        docEdit.view((d) => {
          const r = toggleSolo(d, id, soloMemo);
          soloMemo = r.memo;
          return r.doc;
        });
        return;
      }
      // 目标状态在按下时定死 = 这一层切换后的状态，整次拖扫都往它设
      const nextVisible = !layer.visible;
      docEdit.view((d) => setLayersVisible(d, [id], nextVisible));
      gesture = { kind: "eye", target: nextVisible, lastRow: displayIdsOf(doc).indexOf(id) };
      capture(e.pointerId);
      onInteractionChange(true);
      attach();
      return;
    }

    // 其余区域：按下即选中（PS 同款），并可能是排序的起点
    onSelect(id);
    gesture = { kind: "press", id, startY: e.clientY, pointerId: e.pointerId };
    attach();
  }

  return {
    onPointerDown,
    /** 卸载时收尾：进行中的眼睛拖扫要 end（否则手势快照悬着），监听要摘。 */
    dispose: () => finish(false),
  };
}

export function useLayerListGestures(opts: Latest): {
  listRef: RefObject<HTMLDivElement | null>;
  dragView: DragView | null;
  onPointerDown: (e: ReactPointerEvent<HTMLDivElement>) => void;
} {
  const listRef = useRef<HTMLDivElement>(null);
  const latest = useRef<Latest>(opts);
  latest.current = opts;
  const [dragView, setDragView] = useState<DragView | null>(null);
  const [ctl] = useState(() => createController(latest, listRef, setDragView));
  useEffect(() => () => ctl.dispose(), [ctl]);
  return { listRef, dragView, onPointerDown: ctl.onPointerDown };
}
