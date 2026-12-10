import { useState } from "react";
import { LAYER_EDITOR } from "../../config/settings";
import { fmt } from "../../i18n/format";
import { useMessages } from "../../i18n/useMessages";
import {
  CANVAS_ANCHOR_GRID,
  DEFAULT_CANVAS_ANCHOR,
  type AnchorPos,
  type CanvasAnchor,
} from "../../image/canvasSize";
import { SizeFields } from "./SizeFields";
import { useSizeDraft } from "./useSizeDraft";

/**
 * 画布大小对话框（PS「画布大小」）：宽高（像素 或 百分比）+ 约束比例 + 9 宫格锚点。
 * 百分比按当前画布尺寸换算（100 = 不变）；结果取整到像素，仍受界面下限/上限约束。
 * 数学在 image/canvasSize.ts 与 image/imageSize.ts，这里只管输入与界面。
 */

const ARROW: Record<AnchorPos, Record<AnchorPos, string>> = {
  start: { start: "↖", center: "↑", end: "↗" },
  center: { start: "←", center: "·", end: "→" },
  end: { start: "↙", center: "↓", end: "↘" },
};

export function CanvasSizeDialog({
  current,
  onApply,
  onClose,
}: {
  current: { w: number; h: number };
  onApply: (w: number, h: number, anchor: CanvasAnchor) => void;
  onClose: () => void;
}) {
  const m = useMessages().layerEditor;
  const POS_LABEL: Record<AnchorPos, string> = m.canvasSize.anchorPos;
  const draft = useSizeDraft(current, {
    min: LAYER_EDITOR.minCanvasSidePx,
    max: LAYER_EDITOR.maxCanvasSidePx,
    lock: false,
  });
  const [anchor, setAnchor] = useState<CanvasAnchor>(DEFAULT_CANVAS_ANCHOR);

  const submit = () => {
    if (!draft.px) return;
    onApply(draft.px.w, draft.px.h, anchor);
  };

  return (
    <div
      className="le-modal-mask"
      onPointerDown={(e) => e.stopPropagation()}
      onKeyDown={(e) => {
        // 对话框内的按键到此为止：不冒泡到画布层的窗口级快捷键（同编辑器的模态独占口径）
        e.stopPropagation();
        if (e.key === "Escape") {
          e.preventDefault();
          onClose();
        } else if (e.key === "Enter" && draft.px) {
          e.preventDefault();
          submit();
        }
      }}
    >
      <div className="le-modal le-size-modal le-canvas-modal" role="dialog" aria-label={m.canvasSize.title}>
        <div className="le-modal-head">
          <span>{m.canvasSize.title}</span>
          <span className="le-label">
            {m.canvasSize.current} {current.w}×{current.h}
          </span>
        </div>
        <div className="le-canvas-fields">
          <SizeFields
            draft={draft}
            showLock={false}
            min={LAYER_EDITOR.minCanvasSidePx}
            max={LAYER_EDITOR.maxCanvasSidePx}
            currentLabel=""
          />
          <div className="le-canvas-anchor" role="radiogroup" aria-label={m.canvasSize.anchorAria}>
            {CANVAS_ANCHOR_GRID.map((a) => {
              const on = a.x === anchor.x && a.y === anchor.y;
              return (
                <button
                  key={`${a.y}-${a.x}`}
                  type="button"
                  role="radio"
                  aria-checked={on}
                  className={on ? "on" : undefined}
                  title={fmt(m.canvasSize.anchorTitle, { horizontal: POS_LABEL[a.x], vertical: POS_LABEL[a.y] })}
                  onClick={() => setAnchor(a)}
                >
                  {ARROW[a.y][a.x]}
                </button>
              );
            })}
          </div>
        </div>
        {draft.error && <div className="le-canvas-error">{draft.error}</div>}
        <div className="le-label">{m.canvasSize.hint}</div>
        <div className="le-modal-foot">
          <button type="button" onClick={onClose}>
            {m.dialog.cancel}
          </button>
          <button type="button" disabled={!draft.px} onClick={submit}>
            {m.dialog.apply}
          </button>
        </div>
      </div>
    </div>
  );
}
