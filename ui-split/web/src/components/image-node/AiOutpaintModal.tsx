import { useState } from "react";
import { useFloatPanelDrag } from "../layer-editor/useFloatPanelDrag";
import { useMessages } from "../../i18n/useMessages";
import { fmt } from "../../i18n/format";

/** 浮动面板宽度（px） */
const PANEL_W = 440;
/** 默认停靠位置：右上，与 AI 局部编辑同一处（给右侧面板坞留宽）。 */
const DOCK_RESERVE = 320;

export interface AiOutpaintModalProps {
  open: boolean;
  /** 图片节点标题，显示在标题栏。 */
  nodeTitle?: string;
  /** 源图画布尺寸（用于告诉用户「要补的透明边距是多少」）。 */
  canvasSize?: { w: number; h: number } | null;
  /** 后端量出的四周透明边距（打开面板时前端先本地量一次，给用户看扩多少）。 */
  pads?: { left: number; right: number; top: number; bottom: number } | null;
  loading?: boolean;
  onClose: () => void;
  onSubmit: (params: { prompt: string }) => void;
}

/**
 * AI 扩图浮动面板（非模态，标题栏可拖，形态对齐 AI 局部编辑）。
 *
 * **扩图量不可填**：它由源图的透明边距决定（用户已经把画布拉大了多少就补多少），
 * 这里只展示量出来的数值让用户确认「补的就是我要的范围」。
 * 描述是必填的——实测空描述会让模型把外扩区填成纯色底，等于出一张没内容的补丁图。
 */
export function AiOutpaintModal({
  open,
  nodeTitle,
  canvasSize,
  pads,
  loading = false,
  onClose,
  onSubmit,
}: AiOutpaintModalProps) {
  const m = useMessages();
  const [prompt, setPrompt] = useState("");
  const drag = useFloatPanelDrag(PANEL_W, () => ({ x: window.innerWidth - PANEL_W - DOCK_RESERVE, y: 72 }));

  if (!open) return null;

  const canSubmit = !loading && prompt.trim() !== "";
  const handleConfirm = () => {
    if (!canSubmit) return;
    onSubmit({ prompt: prompt.trim() });
  };
  const padSum = pads ? pads.left + pads.right + pads.top + pads.bottom : 0;

  return (
    <div
      className="le-float-panel"
      role="dialog"
      aria-labelledby="ai-outpaint-title"
      style={{ left: drag.pos.x, top: drag.pos.y, width: PANEL_W }}
      onPointerDown={(e) => e.stopPropagation()}
      onKeyDown={(e) => {
        e.stopPropagation();
        if (e.key === "Escape" && !loading) {
          e.preventDefault();
          onClose();
        } else if (e.key === "Enter" && !e.shiftKey && !loading) {
          e.preventDefault();
          handleConfirm();
        }
      }}
    >
      <div
        className="le-float-panel-head"
        title={m.imageNode.aiOutpaintModal.dragTitle}
        onPointerDown={drag.onHeadPointerDown}
        onPointerMove={drag.onHeadPointerMove}
        onPointerUp={drag.onHeadPointerUp}
        onPointerCancel={drag.onHeadPointerUp}
      >
        <span id="ai-outpaint-title" style={{ fontWeight: 600, fontSize: "var(--fs-lg)" }}>
          {m.imageNode.aiOutpaintModal.title}
        </span>
        <button
          type="button"
          className="le-dialog-btn"
          style={{ padding: "2px 8px", cursor: "pointer" }}
          disabled={loading}
          onClick={onClose}
          title={m.imageNode.aiOutpaintModal.close}
        >
          ✕
        </button>
      </div>

      <div className="le-float-panel-body">
        {/* 范围读数：扩多少由图的透明边距决定，这里只展示，不给输入 */}
        <div
          style={{
            fontSize: "var(--fs-md)",
            padding: "6px 10px",
            borderRadius: 4,
            background: "rgba(46, 108, 172, 0.15)",
            color: "#7cb3ec",
            display: "flex",
            justifyContent: "space-between",
            gap: 8,
          }}
        >
          <strong>{nodeTitle || "Image"}</strong>
          {pads && padSum > 0 ? (
            <span title={m.imageNode.aiOutpaintModal.padsTitle}>
              {fmt(m.imageNode.aiOutpaintModal.padsLine, { l: pads.left, r: pads.right, t: pads.top, b: pads.bottom })}
            </span>
          ) : (
            <span style={{ color: "#ffb4a6" }}>{m.imageNode.aiOutpaintModal.noPads}</span>
          )}
        </div>

        {pads && padSum === 0 && (
          <div
            role="alert"
            style={{ fontSize: "var(--fs-md)", padding: "6px 10px", borderRadius: 4, background: "rgba(200, 80, 60, 0.18)", color: "#ffb4a6" }}
          >
            {m.imageNode.aiOutpaintModal.fullCanvas}
          </div>
        )}

        <div style={{ display: "flex", flexDirection: "column", gap: 4 }}>
          <label style={{ fontSize: "var(--fs-sm)", fontWeight: 500, color: "#9ec9ff" }}>{m.imageNode.aiOutpaintModal.promptLabel}</label>
          <textarea
            className="le-input"
            rows={3}
            value={prompt}
            disabled={loading}
            placeholder={m.imageNode.aiOutpaintModal.promptPlaceholder}
            onChange={(e) => setPrompt(e.target.value)}
            autoFocus
            style={{
              width: "100%",
              resize: "vertical",
              padding: "6px 8px",
              background: "rgba(0,0,0,0.25)",
              color: "#fff",
              borderRadius: 4,
              border: "1px solid rgba(255,255,255,0.15)",
              fontSize: "var(--fs-md)",
            }}
          />
          <span style={{ fontSize: "var(--fs-xs)", color: "rgba(255,255,255,0.45)" }}>
            {m.imageNode.aiOutpaintModal.promptRequired}
          </span>
        </div>

        {canvasSize && (
          <span style={{ fontSize: "var(--fs-xs)", color: "rgba(255,255,255,0.4)" }}>
            {fmt(m.imageNode.aiOutpaintModal.sourceSize, { w: canvasSize.w, h: canvasSize.h })}
          </span>
        )}
      </div>

      <div className="le-float-panel-foot">
        <button
          type="button"
          className="le-dialog-btn"
          disabled={loading}
          onClick={onClose}
          style={{ padding: "6px 16px", cursor: "pointer" }}
        >
          {m.imageNode.aiOutpaintModal.cancel}
        </button>
        <button
          type="button"
          className="le-dialog-btn on"
          disabled={!canSubmit}
          onClick={handleConfirm}
          style={{ padding: "6px 16px", cursor: canSubmit ? "pointer" : "not-allowed" }}
        >
          {loading ? m.imageNode.aiOutpaintModal.running : m.imageNode.aiOutpaintModal.start}
        </button>
      </div>
    </div>
  );
}
