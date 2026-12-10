import { useEffect, useRef, useState } from "react";
import { fmt } from "../../i18n/format";
import { useMessages } from "../../i18n/useMessages";
import type { NumberKnobRange } from "../../types";
import {
  cutoutCatalog,
  cutoutCatalogError,
  cutoutCatalogReady,
  cutoutNearRemoveOf,
  cutoutPlaceholderRange,
  cutoutWordOf,
  defaultCutoutPrompt,
  isCutoutComplete,
  isCutoutKeepShadow,
  loadCutoutPrompts,
  recomposeCutoutPrompt,
  unfilledCutoutPlaceholder,
} from "../../image/cutoutPrompts";
import { useFloatPanelDrag } from "./useFloatPanelDrag";

/** 浮动面板宽度（px） */
const PANEL_W = 540;
/** 默认停靠位置：右上，给右侧面板坞留出的宽度（px） */
const DOCK_RESERVE = 320;

export interface AiRemoveSplitModalProps {
  open: boolean;
  layerName?: string;
  maskBbox?: { x: number; y: number; w: number; h: number } | null;
  loading?: boolean;
  /** 蒙版外扩区间（remove_split 模型能力）；null/缺 = 后端不支持，两行外扩滑块都不渲染 */
  cropExpandRange?: NumberKnobRange | null;
  /** 背景修复链外扩倍数（受控，值由父级持有） */
  removeCropExpand?: number;
  onRemoveCropExpandChange?: (value: number) => void;
  /** 抠图链外扩倍数（受控，值由父级持有） */
  cutoutCropExpand?: number;
  onCutoutCropExpandChange?: (value: number) => void;
  /** 两条链裁剪框的像素尺寸；null = 蒙版未就绪 */
  removeCropSize?: { w: number; h: number } | null;
  cutoutCropSize?: { w: number; h: number } | null;
  onClose: () => void;
  onSubmit: (params: {
    prompt: string;
    cutoutPrompt: string;
    maxSampleEdge: number;
    colorRestore: number;
    cutoutColorRestore: number;
    maskFill: boolean;
    removeCropExpand?: number;
    cutoutCropExpand?: number;
  }) => void;
}

export function AiRemoveSplitModal({
  open,
  layerName,
  maskBbox,
  loading = false,
  cropExpandRange = null,
  removeCropExpand = 1,
  onRemoveCropExpandChange,
  cutoutCropExpand = 1,
  onCutoutCropExpandChange,
  removeCropSize = null,
  cutoutCropSize = null,
  onClose,
  onSubmit,
}: AiRemoveSplitModalProps) {
  const [removePrompt, setRemovePrompt] = useState("");
  // 词库是**单源后端 config**（§13）：未装载时不拿镜像顶上，也不调 defaultCutoutPrompt（它会抛）。
  const catalogReady = cutoutCatalogReady();
  const [cutoutPrompt, setCutoutPrompt] = useState(() => (catalogReady ? defaultCutoutPrompt() : ""));
  const cutoutCatalogRef = catalogReady ? cutoutCatalog() : null;
  const [maxSampleEdge, setMaxSampleEdge] = useState(2048);
  const [showAdvanced, setShowAdvanced] = useState(false);
  const [removeColorMatch, setRemoveColorMatch] = useState(true);
  const [cutoutColorMatch, setCutoutColorMatch] = useState(false);
  const [colorRestore, setColorRestore] = useState(1.0);
  const [maskFill, setMaskFill] = useState(true);
  const [retrying, setRetrying] = useState(false);
  const cutoutRef = useRef<HTMLTextAreaElement>(null);
  // 点按钮后要选中的占位范围；tick 让「连点同一条」也能重新选中
  const [pendingSelect, setPendingSelect] = useState<{ start: number; end: number; tick: number } | null>(null);
  const drag = useFloatPanelDrag(PANEL_W, () => ({ x: window.innerWidth - PANEL_W - DOCK_RESERVE, y: 72 }));
  const m = useMessages().layerEditor;
  const mImage = useMessages().misc.image;

  useEffect(() => {
    const el = cutoutRef.current;
    if (!pendingSelect || !el) return;
    el.focus();
    el.setSelectionRange(pendingSelect.start, pendingSelect.end);
  }, [pendingSelect]);

  if (!open) return null;

  // 词库未装载：只显示错误条（不渲染表单）——镜像兜底已删，没有词库就没法拼提示词（§13 单源）。
  // 重试走既有 loadCutoutPrompts（它自己幂等、失败后清缓存允许重来）。
  if (!cutoutCatalogRef) {
    const detail = cutoutCatalogError();
    return (
      <div
        className="le-float-panel"
        role="dialog"
        aria-labelledby="ai-remove-split-title"
        style={{ left: drag.pos.x, top: drag.pos.y, width: PANEL_W }}
        onPointerDown={(e) => e.stopPropagation()}
      >
        <div
          className="le-float-panel-head"
          title={m.aiRemoveSplit.dragTitle}
          onPointerDown={drag.onHeadPointerDown}
          onPointerMove={drag.onHeadPointerMove}
          onPointerUp={drag.onHeadPointerUp}
          onPointerCancel={drag.onHeadPointerUp}
        >
          <div style={{ display: "flex", alignItems: "center", gap: 8 }}>
            <span style={{ fontSize: 18 }}>✨</span>
            <span id="ai-remove-split-title" style={{ fontWeight: 600, fontSize: "var(--fs-lg)" }}>
              {m.aiRemoveSplit.title}
            </span>
          </div>
          <button
            type="button"
            className="le-dialog-btn"
            style={{ padding: "2px 8px", cursor: "pointer" }}
            onClick={onClose}
            title={m.aiRemoveSplit.closeTitle}
          >
            ✕
          </button>
        </div>
        <div className="le-float-panel-body" style={{ display: "flex", flexDirection: "column", gap: 8 }}>
          <div style={{ fontSize: "var(--fs-md)", color: "#ff8a80", lineHeight: 1.5 }}>
            {fmt(mImage.cutoutPromptsLoadFailed, { detail: detail ?? "-" })}
          </div>
          <button
            type="button"
            className="le-dialog-btn"
            disabled={retrying}
            onClick={() => {
              setRetrying(true);
              void loadCutoutPrompts().finally(() => setRetrying(false));
            }}
          >
            {retrying ? m.aiRemoveSplit.processing : m.aiRemoveSplit.start}
          </button>
        </div>
      </div>
    );
  }

  const unfilled = unfilledCutoutPlaceholder(cutoutPrompt, cutoutCatalogRef);
  // 抠图提示词不许留空（后端同样拒绝）；移除提示词可空，不在这里判
  const cutoutBlank = cutoutPrompt.trim() === "";
  // 对象按钮高亮、补全/保留阴影复选框、贴身移除词都从提示词本身派生，不另存一份状态
  const activeWord = cutoutWordOf(cutoutPrompt);
  const complete = isCutoutComplete(cutoutPrompt, cutoutCatalogRef);
  const nearRemove = cutoutNearRemoveOf(cutoutPrompt, cutoutCatalogRef);
  const keepShadow = isCutoutKeepShadow(cutoutPrompt, cutoutCatalogRef);
  // i18n-exempt: 缺省抠图对象词会拼进发给模型的抠图提示词（prompt 文本），不随界面语言变
  const fallbackWord = cutoutCatalogRef.targets[0]?.word ?? "主体";

  /** 替换整条抠图提示词；【】里是占位词时自动选中它（提示词比较只认后端词库）。 */
  const replaceCutout = (text: string) => {
    setCutoutPrompt(text);
    const range = cutoutPlaceholderRange(text, cutoutCatalogRef);
    setPendingSelect(range ? { ...range, tick: Date.now() } : null);
  };

  const handleConfirm = () => {
    if (loading || unfilled || cutoutBlank) return;
    onSubmit({
      prompt: removePrompt.trim(),
      cutoutPrompt: cutoutPrompt.trim(),
      maxSampleEdge,
      colorRestore: removeColorMatch ? colorRestore : 0,
      cutoutColorRestore: cutoutColorMatch ? colorRestore : 0,
      maskFill,
      removeCropExpand,
      cutoutCropExpand,
    });
  };

  return (
    <div
      className="le-float-panel"
      role="dialog"
      aria-labelledby="ai-remove-split-title"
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
        title={m.aiRemoveSplit.dragTitle}
        onPointerDown={drag.onHeadPointerDown}
        onPointerMove={drag.onHeadPointerMove}
        onPointerUp={drag.onHeadPointerUp}
        onPointerCancel={drag.onHeadPointerUp}
      >
        <div style={{ display: "flex", alignItems: "center", gap: 8 }}>
          <span style={{ fontSize: 18 }}>✨</span>
          <span id="ai-remove-split-title" style={{ fontWeight: 600, fontSize: "var(--fs-lg)" }}>
            {m.aiRemoveSplit.title}
          </span>
        </div>
        <button
          type="button"
          className="le-dialog-btn"
          style={{ padding: "2px 8px", cursor: "pointer" }}
          disabled={loading}
          onClick={onClose}
          title={m.aiRemoveSplit.closeTitle}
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
              background: "rgba(46, 172, 114, 0.12)",
              color: "#2eac72",
              display: "flex",
              justifyContent: "space-between",
            }}
          >
            <strong>{layerName || m.aiRemoveSplit.unnamed}</strong>
            <span>{fmt(m.aiRemoveSplit.maskSize, { w: maskBbox.w, h: maskBbox.h })}</span>
          </div>
        )}

        {/* 提示词 1：背景修复 / 局部重绘 */}
        <div style={{ display: "flex", flexDirection: "column", gap: 4 }}>
          <label style={{ fontSize: "var(--fs-sm)", fontWeight: 500, color: "#9ec9ff" }}>
            {m.aiRemoveSplit.backgroundRepair}
          </label>
          <textarea
            className="le-input"
            rows={2}
            value={removePrompt}
            disabled={loading}
            placeholder={m.aiRemoveSplit.removePlaceholder}
            onChange={(e) => setRemovePrompt(e.target.value)}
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
          {cropExpandRange && (
            <CropExpandRow
              label={m.aiRemoveSplit.cropExpand}
              value={removeCropExpand}
              range={cropExpandRange}
              size={removeCropSize}
              disabled={loading}
              onChange={(v) => onRemoveCropExpandChange?.(v)}
            />
          )}
        </div>

        {/* 提示词 2：主体抠图 */}
        <div style={{ display: "flex", flexDirection: "column", gap: 4 }}>
          <label style={{ fontSize: "var(--fs-sm)", fontWeight: 500, color: "#ffc266" }}>
            {m.aiRemoveSplit.cutout}
          </label>
          <div className="le-cutout-presets" role="group" aria-label={m.aiRemoveSplit.targetsAria}>
            {cutoutCatalogRef.targets.map((target) => (
              <button
                key={target.id}
                type="button"
                className={`le-cutout-preset${activeWord === target.word ? " on" : ""}`}
                disabled={loading}
                title={target.hint}
                onClick={() => replaceCutout(recomposeCutoutPrompt(cutoutPrompt, {}, target.word, cutoutCatalogRef))}
              >
                {target.label}
              </button>
            ))}
          </div>
          <input
            className="le-input"
            type="text"
            value={nearRemove ?? ""}
            disabled={loading}
            placeholder={m.aiRemoveSplit.nearRemovePlaceholder}
            title={m.aiRemoveSplit.nearRemoveTitle}
            onChange={(e) => replaceCutout(recomposeCutoutPrompt(cutoutPrompt, { nearRemove: e.target.value }, fallbackWord, cutoutCatalogRef))}
            style={{
              width: "100%",
              padding: "4px 8px",
              background: "rgba(0,0,0,0.25)",
              color: "#fff",
              borderRadius: 4,
              border: "1px solid rgba(255,255,255,0.15)",
              fontSize: "var(--fs-md)",
            }}
          />
          <div style={{ display: "flex", gap: 16 }}>
            <label className="le-cutout-complete">
              <input
                type="checkbox"
                checked={complete}
                disabled={loading}
                onChange={(e) => replaceCutout(recomposeCutoutPrompt(cutoutPrompt, { complete: e.target.checked }, fallbackWord, cutoutCatalogRef))}
              />
              <span>{m.aiRemoveSplit.complete}</span>
            </label>
            <label className="le-cutout-complete" title={m.aiRemoveSplit.keepShadowTitle}>
              <input
                type="checkbox"
                checked={keepShadow}
                disabled={loading}
                onChange={(e) => replaceCutout(recomposeCutoutPrompt(cutoutPrompt, { keepShadow: e.target.checked }, fallbackWord, cutoutCatalogRef))}
              />
              <span>{m.aiRemoveSplit.keepShadow}</span>
            </label>
          </div>
          <textarea
            ref={cutoutRef}
            className="le-input"
            rows={3}
            value={cutoutPrompt}
            disabled={loading}
            placeholder={defaultCutoutPrompt(cutoutCatalogRef)}
            onChange={(e) => setCutoutPrompt(e.target.value)}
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
          {unfilled && (
            <span className="le-cutout-unfilled" role="alert">
              {fmt(m.aiRemoveSplit.unfilled, { word: unfilled })}
            </span>
          )}
          {!unfilled && cutoutBlank && (
            <span className="le-cutout-unfilled" role="alert">
              {m.aiRemoveSplit.cutoutBlank}
            </span>
          )}
          {cropExpandRange && (
            <CropExpandRow
              label={m.aiRemoveSplit.cropExpand}
              value={cutoutCropExpand}
              range={cropExpandRange}
              size={cutoutCropSize}
              disabled={loading}
              onChange={(v) => onCutoutCropExpandChange?.(v)}
            />
          )}
        </div>

        {/* 抠图采样长边 */}
        <div style={{ display: "flex", flexDirection: "column", gap: 6 }}>
          <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
            <span style={{ fontSize: "var(--fs-sm)", fontWeight: 500 }}>{m.aiRemoveSplit.sampleEdge}</span>
            <div style={{ display: "flex", gap: 6 }}>
              {[1536, 2048, 2560, 3840].map((val) => (
                <button
                  key={val}
                  type="button"
                  disabled={loading}
                  className={`le-dialog-btn${maxSampleEdge === val ? " on" : ""}`}
                  style={{
                    padding: "3px 10px",
                    fontSize: "var(--fs-md)",
                    background: maxSampleEdge === val ? "#2e6bac" : "rgba(255,255,255,0.06)",
                    color: maxSampleEdge === val ? "#fff" : "rgba(255,255,255,0.8)",
                    border: "1px solid " + (maxSampleEdge === val ? "#4992e8" : "rgba(255,255,255,0.1)"),
                    borderRadius: 4,
                    cursor: "pointer",
                  }}
                  onClick={() => setMaxSampleEdge(val)}
                >
                  {val}
                </button>
              ))}
            </div>
          </div>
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
            <span>{showAdvanced ? "▼" : "▶"} {m.aiRemoveSplit.advanced}</span>
          </button>

          {showAdvanced && (
            <div style={{ display: "flex", flexWrap: "wrap", gap: "8px 16px", marginTop: 8, padding: "8px 10px", background: "rgba(0,0,0,0.15)", borderRadius: 4 }}>
              <label style={{ display: "flex", alignItems: "center", gap: 6, fontSize: "var(--fs-md)", cursor: "pointer" }}>
                <input
                  type="checkbox"
                  checked={removeColorMatch}
                  disabled={loading}
                  onChange={(e) => setRemoveColorMatch(e.target.checked)}
                />
                <span>{m.aiRemoveSplit.removeColorMatch}</span>
              </label>
              <label style={{ display: "flex", alignItems: "center", gap: 6, fontSize: "var(--fs-md)", cursor: "pointer" }}>
                <input
                  type="checkbox"
                  checked={cutoutColorMatch}
                  disabled={loading}
                  onChange={(e) => setCutoutColorMatch(e.target.checked)}
                />
                <span>{m.aiRemoveSplit.cutoutColorMatch}</span>
              </label>
              <label style={{ display: "flex", alignItems: "center", gap: 6, fontSize: "var(--fs-md)" }}>
                <span>{m.aiRemoveSplit.colorRestore}</span>
                <input
                  type="number"
                  min={0.1}
                  max={1.0}
                  step={0.1}
                  disabled={loading || (!removeColorMatch && !cutoutColorMatch)}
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
                <span>{m.aiRemoveSplit.maskFill}</span>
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
          disabled={loading || unfilled !== null || cutoutBlank}
          onClick={handleConfirm}
          style={{
            padding: "6px 20px",
            background: "#2eac72",
            borderColor: "#3cdb93",
            color: "#fff",
            fontWeight: 600,
            cursor: loading ? "wait" : "pointer",
          }}
        >
          {loading ? m.aiRemoveSplit.processing : m.aiRemoveSplit.start}
        </button>
      </div>
    </div>
  );
}

/** 蒙版外扩滑块一行：倍数 + 滑块 + 裁剪框像素尺寸。 */
export function CropExpandRow({
  label,
  value,
  range,
  size,
  disabled,
  onChange,
}: {
  label: string;
  value: number;
  range: NumberKnobRange;
  size: { w: number; h: number } | null;
  disabled: boolean;
  onChange: (value: number) => void;
}) {
  return (
    <div className="le-crop-expand-row">
      <span className="le-crop-expand-label">
        {label} ×{value}
      </span>
      <input
        type="range"
        min={range.min}
        max={range.max}
        step={range.step}
        value={value}
        disabled={disabled}
        onChange={(e) => onChange(Number(e.target.value))}
      />
      <span className="le-crop-expand-size">{size ? `${size.w}×${size.h} px` : ""}</span>
    </div>
  );
}
