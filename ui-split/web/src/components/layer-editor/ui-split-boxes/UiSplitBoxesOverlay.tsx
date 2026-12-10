import { Fragment, useEffect } from "react";
import { LAYER_EDITOR } from "../../../config/settings";
import { fmt } from "../../../i18n/format";
import { useMessages } from "../../../i18n/useMessages";
import type { CropRect } from "../../../image/crop";
import type { UiSplitElementView } from "../useUiSplitJob";
import type { UndoEntry } from "../useEditorLoop";
import { textBoxHandlePoints, type TextBoxHandle } from "../text-box/textBoxGeometry";
import { useBoxDrag } from "./useBoxDrag";

/** 元素框颜色（状态）；取值在 app.css :root 的 --ui-split-* 令牌里，本文件不写死色值。 */
const BOX_COLORS: Record<UiSplitElementView["liveState"], string> = {
  todo: "var(--ui-split-box-todo)",
  running: "var(--ui-split-running)",
  done: "var(--ui-split-done)",
  abandoned: "var(--ui-split-abandoned)",
};

/** 缩放手柄光标（方向语义）。 */
const HANDLE_CURSOR: Record<TextBoxHandle, string> = {
  nw: "nwse-resize",
  se: "nwse-resize",
  ne: "nesw-resize",
  sw: "nesw-resize",
  n: "ns-resize",
  s: "ns-resize",
  e: "ew-resize",
  w: "ew-resize",
};

/**
 * 框的叠放次序（纯函数）：用元素自带的层级 `z`（越大越在上，与后端「从顶往下」抠图同一口径），
 * z 相同按清单顺序；返回 id → zIndex（从 1 起）。不按清单顺序叠，否则 z 高的小框会被排在后面的低层大框盖住。
 */
export function stackRankOf(elements: UiSplitElementView[]): Map<string, number> {
  const sorted = elements.map((e, i) => ({ id: e.id, z: e.z, i })).sort((a, b) => a.z - b.z || a.i - b.i);
  return new Map(sorted.map((s, idx) => [s.id, idx + 1]));
}

/**
 * 拆 UI 元素框叠加层（画布上的 bbox）：颜色=状态；点框选中元素；
 * 作业进行中可**拖动平移**框；选中后框的八个手柄可**缩放**（与文字框同一套手柄几何）。
 * 落库都走后端唯一入口 moveBox（改框后旧抠图按规则作废，要重抠）。
 */
export function UiSplitBoxesOverlay({
  elements,
  selectedElementId,
  onPickElement,
  toScreen,
  zoom,
  bounds,
  canMove,
  moveBox,
  record,
}: {
  elements: UiSplitElementView[];
  selectedElementId: string | null;
  onPickElement: (elementId: string, elementName: string) => void;
  toScreen: (x: number, y: number) => { x: number; y: number };
  zoom: number;
  /** 原图像素尺寸（拖动夹在其中）。 */
  bounds: { w: number; h: number };
  /** 作业进行中才能拖 / 缩（已停止/完成的作业后端也会拒）。 */
  canMove: boolean;
  moveBox: (elementId: string, x: number, y: number, w: number, h: number) => Promise<void>;
  /** 撤销栈入口（用户拖动/缩放成功落库后入栈；撤销经同一个 moveBox 写回）。 */
  record: (entry: UndoEntry) => void;
}) {
  const m = useMessages().layerEditor;
  const { handleSizePx, minSizePx } = LAYER_EDITOR.uiSplit;
  const drag = useBoxDrag({
    bounds,
    minSize: minSizePx,
    commit: (id, r, before) => {
      const write = (rect: CropRect) => moveBox(id, rect.x, rect.y, rect.w, rect.h);
      const sameSize = Math.abs(r.w - before.w) < 0.5 && Math.abs(r.h - before.h) < 0.5;
      return write(r).then(() =>
        record({
          kind: "splitBox",
          label: sameSize ? m.boxHistory.splitMove : m.boxHistory.splitResize,
          before,
          after: r,
          write: (rect) => {
            write(rect).catch((err) => console.error("ui-split moveBox failed", err));
          },
        }),
      );
    },
    onClick: (id) => {
      const el = elements.find((e) => e.id === id);
      if (el) onPickElement(el.id, el.name);
    },
  });

  // 回源后元素真实矩形追上了「已落点」→ 清掉它
  const { settled, syncWith } = drag;
  useEffect(() => {
    if (!settled) return;
    const el = elements.find((e) => e.id === settled.id);
    if (el) syncWith(el.id, el.bbox);
  }, [elements, settled, syncWith]);

  const stroke = Math.max(1, LAYER_EDITOR.uiSplit.boxStrokePx / Math.max(0.25, zoom));
  const rank = stackRankOf(elements);
  const half = handleSizePx / 2;
  return (
    <>
      {elements.map((e) => {
        const live = drag.preview?.id === e.id ? drag.preview : settled?.id === e.id ? settled : null;
        const r: CropRect = live ?? e.bbox;
        const p = toScreen(r.x, r.y);
        const q = toScreen(r.x + r.w, r.y + r.h);
        const color = BOX_COLORS[e.liveState];
        const selected = selectedElementId === e.id;
        const editable = canMove && selected;
        return (
          <Fragment key={e.id}>
            <div
              role="button"
              tabIndex={-1}
              title={`${fmt(m.uiSplitBoxes.boxTitle, {
                id: e.id,
                name: e.name,
                status: e.liveState === "abandoned"
                  ? fmt(m.uiSplitBoxes.abandonedWith, { reason: e.abandonReason ?? "" })
                  : m.uiSplitBoxes.stateLabel[e.liveState],
              })}${canMove ? `\n${m.uiSplitBoxes.moveHint}` : ""}`}
              style={{
                position: "absolute",
                left: p.x,
                top: p.y,
                width: Math.max(2, q.x - p.x),
                height: Math.max(2, q.y - p.y),
                border: `${stroke}px ${e.liveState === "abandoned" ? "dashed" : "solid"} ${color}`,
                // 圆形元素（shape=ellipse：框内切圆/椭圆）画成圆，与后端遮罩形状一致
                borderRadius: e.shape === "ellipse" ? "50%" : undefined,
                pointerEvents: "auto",
                // 叠放：按元素自带层级 z（高层在上）；正在拖的置顶，拖过别的框时不被盖住
                zIndex: drag.preview?.id === e.id ? elements.length + 1 : (rank.get(e.id) ?? 0),
                cursor: canMove ? (drag.preview?.id === e.id ? "grabbing" : "grab") : "pointer",
                touchAction: "none",
                outline: selected ? "2px solid var(--ui-split-selected-outline)" : "none",
              }}
              onPointerDown={canMove ? (ev) => drag.begin(ev, { id: e.id, bbox: r }, zoom, "move") : undefined}
              onPointerMove={canMove ? drag.move : undefined}
              onPointerUp={canMove ? drag.end : undefined}
              onPointerCancel={canMove ? drag.cancel : undefined}
              onClick={canMove ? undefined : () => onPickElement(e.id, e.name)}
            >
              <span
                style={{
                  position: "absolute",
                  left: 0,
                  top: 0,
                  transform: "translateY(-100%)",
                  fontSize: LAYER_EDITOR.uiSplit.boxLabelFontPx,
                  lineHeight: 1,
                  padding: `${LAYER_EDITOR.uiSplit.boxLabelPadPx}px ${LAYER_EDITOR.uiSplit.boxLabelPadPx + 2}px`,
                  background: "var(--ui-split-label-bg)",
                  color,
                  whiteSpace: "nowrap",
                }}
              >
                {e.id} {e.name}
              </span>
            </div>
            {/* 手柄与框并列（不嵌套）：按下手柄只走缩放手势，不冒泡到框的平移手势 */}
            {editable &&
              textBoxHandlePoints(r).map((pt) => {
                const s = toScreen(pt.x, pt.y);
                return (
                  <div
                    key={pt.id}
                    className="text-box-handle"
                    data-handle={pt.id}
                    style={{
                      left: s.x - half,
                      top: s.y - half,
                      width: handleSizePx,
                      height: handleSizePx,
                      zIndex: elements.length + 2,
                      cursor: HANDLE_CURSOR[pt.id],
                    }}
                    onPointerDown={(ev) => drag.begin(ev, { id: e.id, bbox: r }, zoom, pt.id)}
                    onPointerMove={drag.move}
                    onPointerUp={drag.end}
                    onPointerCancel={drag.cancel}
                  />
                );
              })}
          </Fragment>
        );
      })}
    </>
  );
}
