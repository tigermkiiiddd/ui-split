import { useState } from "react";
import { LAYER_EDITOR } from "../../config/settings";
import { useMessages } from "../../i18n/useMessages";
import { RESAMPLE_OPTIONS, type ResampleMode } from "../../image/resample";
import { SizeFields } from "./SizeFields";
import { useSizeDraft } from "./useSizeDraft";

/**
 * 图像大小对话框（PS「图像大小」）：画布与全部内容一起等比缩放，像素按所选重采样真正重画。
 * 约束比例默认开启；重采样下拉默认 = 当前保存的模式（邻近，除非用户改过）。
 */
export function ImageSizeDialog({
  current,
  defaultMode,
  onApply,
  onClose,
}: {
  current: { w: number; h: number };
  defaultMode: ResampleMode;
  onApply: (w: number, h: number, mode: ResampleMode) => void;
  onClose: () => void;
}) {
  const m = useMessages().layerEditor;
  const draft = useSizeDraft(current, {
    min: LAYER_EDITOR.minCanvasSidePx,
    max: LAYER_EDITOR.maxCanvasSidePx,
    lock: true,
  });
  const [mode, setMode] = useState<ResampleMode>(defaultMode);
  const hint = RESAMPLE_OPTIONS.find((o) => o.mode === mode)?.hint;

  const submit = () => {
    if (!draft.px) return;
    onApply(draft.px.w, draft.px.h, mode);
  };

  return (
    <div
      className="le-modal-mask"
      onPointerDown={(e) => e.stopPropagation()}
      onKeyDown={(e) => {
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
      <div className="le-modal le-size-modal le-image-modal" role="dialog" aria-label={m.imageSize.title}>
        <div className="le-modal-head">
          <span>{m.imageSize.title}</span>
          <span className="le-label">
            {m.canvasSize.current} {current.w}×{current.h}
          </span>
        </div>
        <SizeFields
          draft={draft}
          showLock
          min={LAYER_EDITOR.minCanvasSidePx}
          max={LAYER_EDITOR.maxCanvasSidePx}
          currentLabel=""
        />
        <label className="le-label" title={hint}>
          {m.imageSize.resample}
          <select
            className="le-select"
            aria-label={m.imageSize.resampleAria}
            value={mode}
            onChange={(e) => setMode(e.target.value as ResampleMode)}
          >
            {RESAMPLE_OPTIONS.map((o) => (
              <option key={o.mode} value={o.mode} title={o.hint}>
                {o.label}
              </option>
            ))}
          </select>
        </label>
        {draft.error && <div className="le-canvas-error">{draft.error}</div>}
        <div className="le-label">{m.imageSize.hint}</div>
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
