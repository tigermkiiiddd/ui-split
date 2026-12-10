import { useState } from "react";
import { fmt } from "../../i18n/format";
import { useMessages } from "../../i18n/useMessages";
import { useFloatPanelDrag } from "./useFloatPanelDrag";

/** 浮动面板宽度（px） */
const PANEL_W = 460;
/** 默认停靠位置：右上，给右侧面板坞留出的宽度（px） */
const DOCK_RESERVE = 320;

export interface AiInpaintModalProps {
  open: boolean;
  layerName?: string;
  maskBbox?: { x: number; y: number; w: number; h: number } | null;
  loading?: boolean;
  /** 局部编辑模型是否允许空提示词（来自 capabilities.promptOptional，由调用方计算）。 */
  promptOptional?: boolean;
  /** providers 已加载但找不到声明 editor_inpaint 的模型。 */
  modelMissing?: boolean;
  onClose: () => void;
  onSubmit: (params: {
    prompt: string;
    colorRestore: number;
    maskFill: boolean;
  }) => void;
}

/** 能否提交：处理中禁止；提示词必填的模型要求非空白提示词。 */
export function canSubmitInpaint({
  prompt,
  promptOptional,
  loading,
}: {
  prompt: string;
  promptOptional: boolean;
  loading: boolean;
}): boolean {
  if (loading) return false;
  return promptOptional || prompt.trim() !== "";
}

/** AI 局部编辑浮动面板（非模态：不压暗、不挡画布，标题栏可拖）：按蒙版圈定范围、按提示词改画（编辑器局部重绘工作流）。
 *  提示词能否留空由模型能力 promptOptional 决定（前端门控 + 后端同一判据校验）。 */
export function AiInpaintModal({
  open,
  layerName,
  maskBbox,
  loading = false,
  promptOptional = false,
  modelMissing = false,
  onClose,
  onSubmit,
}: AiInpaintModalProps) {
  const [prompt, setPrompt] = useState("");
  const [showAdvanced, setShowAdvanced] = useState(false);
  const [colorRestore, setColorRestore] = useState(1.0);
  const [maskFill, setMaskFill] = useState(true);
  const drag = useFloatPanelDrag(PANEL_W, () => ({ x: window.innerWidth - PANEL_W - DOCK_RESERVE, y: 72 }));
  const m = useMessages().layerEditor;

  if (!open) return null;

  const canSubmit = canSubmitInpaint({ prompt, promptOptional, loading });

  const handleConfirm = () => {
    if (!canSubmit) return;
    onSubmit({
      prompt: prompt.trim(),
      colorRestore,
      maskFill,
    });
  };

  return (
    <div
      className="le-float-panel"
      role="dialog"
      aria-labelledby="ai-inpaint-title"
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
        title={m.aiInpaint.dragTitle}
        onPointerDown={drag.onHeadPointerDown}
        onPointerMove={drag.onHeadPointerMove}
        onPointerUp={drag.onHeadPointerUp}
        onPointerCancel={drag.onHeadPointerUp}
      >
        <span id="ai-inpaint-title" style={{ fontWeight: 600, fontSize: "var(--fs-lg)" }}>
          {m.aiInpaint.title}
        </span>
        <button
          type="button"
          className="le-dialog-btn"
          style={{ padding: "2px 8px", cursor: "pointer" }}
          disabled={loading}
          onClick={onClose}
          title={m.aiInpaint.closeTitle}
        >
          ✕
        </button>
      </div>

      <div className="le-float-panel-body">
        {maskBbox && (
          <div
            style={{
              fontSize: "var(--fs-md)",
              padding: "6px 10px",
              borderRadius: 4,
              background: "rgba(46, 108, 172, 0.15)",
              color: "#7cb3ec",
              display: "flex",
              justifyContent: "space-between",
            }}
          >
            <strong>{layerName || m.aiInpaint.unnamed}</strong>
            <span>{fmt(m.aiInpaint.maskSize, { w: maskBbox.w, h: maskBbox.h })}</span>
          </div>
        )}

        {modelMissing && (
          <div
            role="alert"
            style={{ fontSize: "var(--fs-md)", padding: "6px 10px", borderRadius: 4, background: "rgba(200, 80, 60, 0.18)", color: "#ffb4a6" }}
          >
            {m.aiInpaint.modelMissing}
          </div>
        )}

        {/* 编辑提示词（promptOptional 模型可留空 = 纯移除） */}
        <div style={{ display: "flex", flexDirection: "column", gap: 4 }}>
          <label style={{ fontSize: "var(--fs-sm)", fontWeight: 500, color: "#9ec9ff" }}>{m.aiInpaint.promptLabel}</label>
          <textarea
            className="le-input"
            rows={3}
            value={prompt}
            disabled={loading}
            placeholder={promptOptional ? m.aiInpaint.promptOptionalPlaceholder : m.aiInpaint.promptRequiredPlaceholder}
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
        </div>

        {/* 高级选项折叠 */}
        <div style={{ borderTop: "1px solid rgba(255,255,255,0.06)", paddingTop: 8 }}>
          <button
            type="button"
            disabled={loading}
            onClick={() => setShowAdvanced((v) => !v)}
            style={{
              background: "none",
              border: "none",
              color: "rgba(255,255,255,0.6)",
              fontSize: "var(--fs-md)",
              cursor: "pointer",
              padding: 0,
              display: "flex",
              alignItems: "center",
              gap: 4,
            }}
          >
            <span>{showAdvanced ? "▼" : "▶"} {m.aiInpaint.advanced}</span>
          </button>

          {showAdvanced && (
            <div style={{ display: "flex", gap: 16, marginTop: 8, padding: "8px 10px", background: "rgba(0,0,0,0.15)", borderRadius: 4 }}>
              <label style={{ display: "flex", alignItems: "center", gap: 6, fontSize: "var(--fs-md)" }}>
                <span>{m.aiInpaint.colorRestore}</span>
                <input
                  type="number"
                  min={0.1}
                  max={1.0}
                  step={0.1}
                  disabled={loading}
                  value={colorRestore}
                  onChange={(e) => setColorRestore(Math.max(0.1, Math.min(1.0, Number(e.target.value) || 1.0)))}
                  style={{ width: 55, padding: "2px 4px", fontSize: "var(--fs-md)" }}
                />
              </label>
              <label style={{ display: "flex", alignItems: "center", gap: 6, fontSize: "var(--fs-md)", cursor: "pointer" }}>
                <input
                  type="checkbox"
                  checked={maskFill}
                  disabled={loading}
                  onChange={(e) => setMaskFill(e.target.checked)}
                />
                <span>{m.aiInpaint.maskFill}</span>
              </label>
            </div>
          )}
        </div>
      </div>

      {/* 底部按钮（不随内容滚动） */}
      <div className="le-float-panel-foot">
        <button
          type="button"
          className="le-dialog-btn"
          disabled={loading}
          onClick={onClose}
          style={{ padding: "6px 16px", cursor: "pointer" }}
        >
          {m.dialog.cancel}
        </button>
        <button
          type="button"
          className="le-dialog-btn on"
          disabled={!canSubmit}
          onClick={handleConfirm}
          style={{
            padding: "6px 20px",
            background: "#2e6bac",
            borderColor: "#4992e8",
            color: "#fff",
            fontWeight: 600,
            cursor: loading ? "wait" : canSubmit ? "pointer" : "not-allowed",
            opacity: canSubmit ? 1 : 0.5,
          }}
        >
          {loading ? m.aiInpaint.processing : m.aiInpaint.start}
        </button>
      </div>
    </div>
  );
}
