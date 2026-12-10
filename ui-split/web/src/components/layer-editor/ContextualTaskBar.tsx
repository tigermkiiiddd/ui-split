import { useMessages } from "../../i18n/useMessages";

export interface ContextualTaskBarProps {
  hasSelection: boolean;
  hasMask: boolean;
  isMaskEditing: boolean;
  maskOverlay: boolean;
  onToggleMaskOverlay: () => void;
  onOpenAiRemoveSplit: () => void;
  onOpenAiInpaint: () => void;
  onInvertSelection?: () => void;
  onDeselect: () => void;
  onCopy: () => void;
  onCut: () => void;
  onDelete: () => void;
}

export function ContextualTaskBar({
  hasSelection,
  hasMask,
  isMaskEditing,
  maskOverlay,
  onToggleMaskOverlay,
  onOpenAiRemoveSplit,
  onOpenAiInpaint,
  onInvertSelection,
  onDeselect,
  onCopy,
  onCut,
  onDelete,
}: ContextualTaskBarProps) {
  const m = useMessages().layerEditor;
  // 没有任何选区或蒙版时不渲染
  if (!hasSelection && !hasMask && !isMaskEditing) return null;

  return (
    <div
      className="le-contextual-task-bar"
      onPointerDown={(e) => e.stopPropagation()}
      style={{
        position: "absolute",
        bottom: 24,
        left: "50%",
        transform: "translateX(-50%)",
        zIndex: 50,
        display: "flex",
        alignItems: "center",
        gap: 6,
        padding: "6px 12px",
        background: "rgba(30, 30, 36, 0.94)",
        backdropFilter: "blur(12px)",
        border: "1px solid rgba(255, 255, 255, 0.15)",
        borderRadius: 24,
        boxShadow: "0 8px 24px rgba(0,0,0,0.5)",
        color: "#fff",
        fontSize: "var(--fs-md)",
        userSelect: "none",
        animation: "fadeIn 0.15s ease-out",
      }}
    >
      {/* 蒙版专属动作：AI 智能移除与拆图 */}
      {(hasMask || isMaskEditing) && (
        <>
          <button
            type="button"
            className="le-btn-ai-remove-split"
            onClick={onOpenAiRemoveSplit}
            title={m.contextualTask.removeSplitTitle}
            style={{
              display: "flex",
              alignItems: "center",
              gap: 4,
              padding: "4px 12px",
              background: "linear-gradient(135deg, #2563eb, #3b82f6)",
              color: "#fff",
              border: "none",
              borderRadius: 16,
              fontWeight: 600,
              cursor: "pointer",
              boxShadow: "0 2px 6px rgba(37,99,235,0.4)",
            }}
          >
            <span>✨</span>
            <span>{m.plugins.ai.removeSplit}</span>
          </button>

          <button
            type="button"
            className="le-btn-ai-remove-split"
            onClick={onOpenAiInpaint}
            title={m.contextualTask.inpaintTitle}
            style={{
              display: "flex",
              alignItems: "center",
              gap: 4,
              padding: "4px 12px",
              background: "linear-gradient(135deg, #1d4ed8, #2563eb)",
              color: "#fff",
              border: "none",
              borderRadius: 16,
              fontWeight: 600,
              cursor: "pointer",
              boxShadow: "0 2px 6px rgba(29,78,216,0.4)",
            }}
          >
            <span>🖌️</span>
            <span>{m.plugins.ai.inpaint}</span>
          </button>

          {isMaskEditing && (
            <button
              type="button"
              className={maskOverlay ? "on" : undefined}
              onClick={onToggleMaskOverlay}
              title={m.contextualTask.maskOverlayTitle}
              style={{
                padding: "4px 10px",
                borderRadius: 14,
                cursor: "pointer",
                background: maskOverlay ? "#2eac72" : "rgba(255,255,255,0.1)",
                border: "none",
                color: "#fff",
              }}
            >
              {m.contextualTask.maskOverlay}
            </button>
          )}

          {hasSelection && (
            <div style={{ width: 1, height: 16, background: "rgba(255,255,255,0.2)", margin: "0 2px" }} />
          )}
        </>
      )}

      {/* 选区快捷动作 */}
      {hasSelection && (
        <>
          {onInvertSelection && (
            <button
              type="button"
              onClick={onInvertSelection}
              title={m.plugins.select.invertHint}
              style={{ padding: "4px 8px", background: "none", border: "none", color: "#e0e0e0", cursor: "pointer" }}
            >
              {m.contextualTask.invert}
            </button>
          )}
          <button
            type="button"
            onClick={onCopy}
            title={m.contextualTask.copyTitle}
            style={{ padding: "4px 8px", background: "none", border: "none", color: "#e0e0e0", cursor: "pointer" }}
          >
            {m.contextualTask.copy}
          </button>
          <button
            type="button"
            onClick={onCut}
            title={m.contextualTask.cutTitle}
            style={{ padding: "4px 8px", background: "none", border: "none", color: "#e0e0e0", cursor: "pointer" }}
          >
            {m.contextualTask.cut}
          </button>
          <button
            type="button"
            onClick={onDelete}
            title={m.contextualTask.deleteTitle}
            style={{ padding: "4px 8px", background: "none", border: "none", color: "#e0e0e0", cursor: "pointer" }}
          >
            {m.contextualTask.delete}
          </button>
          <button
            type="button"
            onClick={onDeselect}
            title={m.contextualTask.deselectTitle}
            style={{
              padding: "4px 10px",
              background: "rgba(255,255,255,0.12)",
              border: "none",
              borderRadius: 14,
              color: "#fff",
              cursor: "pointer",
            }}
          >
            {m.contextualTask.deselect}
          </button>
        </>
      )}
    </div>
  );
}
