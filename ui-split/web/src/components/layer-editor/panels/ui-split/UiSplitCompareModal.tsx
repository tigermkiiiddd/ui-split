import { useEffect, useId, useMemo, useState } from "react";
import { createPortal } from "react-dom";
import type { UiSplitAttemptView, UiSplitElementView } from "../../useUiSplitJob";
import { fmt } from "../../../../i18n/format";
import { useMessages } from "../../../../i18n/useMessages";
import { UiSplitIcon, type UiSplitIconName } from "./UiSplitIcon";
import {
  ATTEMPT_STATE,
  attemptIconKey,
  attemptStateText,
  attemptTone,
  paddedCropRect,
  refCropVariantId,
  variantImageUrl,
  type Bbox,
} from "./uiSplitViewModel";

export type CompareSlotKey = "ref" | "cutout" | "alpha" | "removal";
export type CompareViewMode = "single" | "grid";

export const COMPARE_SLOTS: readonly CompareSlotKey[] = ["ref", "cutout", "alpha", "removal"];

interface SlotMeta {
  key: CompareSlotKey;
  label: string;
  icon: UiSplitIconName;
  variantId: string | null;
  problem: boolean;
}

function buildSlots(
  element: UiSplitElementView,
  attempt: UiSplitAttemptView | null,
  labels: { refCrop: string; cutoutResult: string; alpha: string; removalResult: string }
): SlotMeta[] {
  const failed = attempt?.state === ATTEMPT_STATE.failed;
  const refVar = refCropVariantId(element, attempt);
  const cutoutVar = attempt?.variantId ?? null;
  const removalVar = attempt?.removalVariantId ?? null;
  return [
    { key: "ref", label: labels.refCrop, icon: "photo", variantId: refVar, problem: false },
    { key: "cutout", label: labels.cutoutResult, icon: "scissors", variantId: cutoutVar, problem: failed && !cutoutVar },
    { key: "alpha", label: labels.alpha, icon: "contrast", variantId: cutoutVar, problem: false },
    {
      key: "removal",
      label: labels.removalResult,
      icon: "eraser",
      variantId: removalVar,
      problem: failed && !removalVar,
    },
  ];
}

/** 单格高清画面渲染：参照裁片/移除底图走同裁切框 SVG viewBox 1:1 对齐，抠图/透明通道走原图全分辨率。 */
function CompareSlotMedia({
  slot,
  crop,
  source,
  emptyLabel,
}: {
  slot: SlotMeta;
  crop: Bbox;
  source: { width: number; height: number };
  emptyLabel: string;
}) {
  const clipId = useId();
  if (!slot.variantId) {
    return <div className="ui-split-cmp-empty">{emptyLabel}</div>;
  }
  if (slot.key === "ref" || slot.key === "removal") {
    return (
      <svg
        className="ui-split-cmp-crop-svg"
        role="img"
        aria-label={slot.label}
        viewBox={`${crop.x} ${crop.y} ${crop.w} ${crop.h}`}
        preserveAspectRatio="xMidYMid meet"
      >
        <defs>
          <clipPath id={clipId}>
            <rect x={crop.x} y={crop.y} width={crop.w} height={crop.h} />
          </clipPath>
        </defs>
        <image
          href={variantImageUrl(slot.variantId)}
          x={0}
          y={0}
          width={source.width}
          height={source.height}
          preserveAspectRatio="none"
          clipPath={`url(#${clipId})`}
        />
      </svg>
    );
  }
  if (slot.key === "alpha") {
    return (
      <img
        className="ui-split-alpha-img"
        src={variantImageUrl(slot.variantId)}
        alt={slot.label}
        draggable={false}
      />
    );
  }
  return (
    <img
      className="ui-split-cutout-img"
      src={variantImageUrl(slot.variantId)}
      alt={slot.label}
      draggable={false}
    />
  );
}

function stageToneClass(key: CompareSlotKey): string {
  if (key === "cutout") return " ui-split-checker-lg";
  if (key === "alpha") return " ui-split-alpha";
  return "";
}

/**
 * 拆 UI 元素详情四格大图对比弹窗（portal 挂到 document.body，避免被浮窗裁剪或 z-index 遮挡）。
 * 支持：单图放大（默认点哪格开哪格，←/→ 或按钮切格）与 2×2 四格并排大图对比一键切换，顶栏可切尝试 seq。
 */
export function UiSplitCompareModal({
  element,
  source,
  attemptIndex,
  onPickAttempt,
  initialSlot,
  onClose,
}: {
  element: UiSplitElementView;
  source: { variantId: string; width: number; height: number };
  attemptIndex: number;
  onPickAttempt: (index: number) => void;
  initialSlot: CompareSlotKey;
  onClose: () => void;
}) {
  const m = useMessages();
  const ui = m.layerEditorPanels.uiSplit;
  const d = ui.elementDetail;
  const cm = ui.compareModal;

  const [mode, setMode] = useState<CompareViewMode>("single");
  const [activeSlot, setActiveSlot] = useState<CompareSlotKey>(initialSlot);

  const attempts = element.attempts;
  const index = attempts.length === 0 ? -1 : Math.max(0, Math.min(attemptIndex, attempts.length - 1));
  const attempt = index >= 0 ? attempts[index]! : null;

  const crop = useMemo(() => paddedCropRect(element.bbox, source, 0.15), [element.bbox, source]);
  const slots = useMemo(
    () => buildSlots(element, attempt, d),
    [element, attempt, d]
  );
  const currentIdx = Math.max(0, COMPARE_SLOTS.indexOf(activeSlot));
  const currentSlot = slots[currentIdx]!;

  const stepSlot = (delta: number) => {
    setActiveSlot((cur) => {
      const idx = COMPARE_SLOTS.indexOf(cur);
      return COMPARE_SLOTS[(idx + delta + COMPARE_SLOTS.length) % COMPARE_SLOTS.length]!;
    });
  };

  useEffect(() => {
    const onKeyDown = (ev: KeyboardEvent) => {
      if (ev.key === "Escape") {
        ev.preventDefault();
        ev.stopPropagation();
        onClose();
        return;
      }
      if (mode === "single" && (ev.key === "ArrowLeft" || ev.key === "ArrowRight")) {
        ev.preventDefault();
        ev.stopPropagation();
        stepSlot(ev.key === "ArrowLeft" ? -1 : 1);
      }
    };
    window.addEventListener("keydown", onKeyDown, true);
    return () => window.removeEventListener("keydown", onKeyDown, true);
  }, [mode, onClose]);

  const modal = (
    <div
      className="ui-split-cmp-mask"
      onPointerDown={(ev) => ev.stopPropagation()}
      onClick={(ev) => {
        if (ev.target === ev.currentTarget) onClose();
      }}
    >
      <div
        className="ui-split-cmp-modal"
        role="dialog"
        aria-modal="true"
        aria-label={fmt(cm.dialogLabel, { name: element.name })}
      >
        <div className="ui-split-cmp-head">
          <div className="ui-split-cmp-title-group">
            <span className="ui-split-cmp-title">{element.name}</span>
            <span className="ui-split-cmp-id">{element.id}</span>
            {attempts.length > 1 && (
              <div className="ui-split-cmp-attempts" role="group" aria-label={cm.attemptGroup}>
                {attempts.map((att, i) => (
                  <button
                    key={att.seq}
                    type="button"
                    className="ui-split-cmp-att-btn"
                    data-tone={attemptTone(att.state)}
                    aria-pressed={i === index}
                    title={fmt(ui.attemptTitle, { index: i + 1, state: attemptStateText(att.state) })}
                    onClick={() => onPickAttempt(i)}
                  >
                    <UiSplitIcon
                      name={attemptIconKey(att.state)}
                      size={11}
                      spin={att.state === ATTEMPT_STATE.running}
                    />
                    <span>{fmt(cm.attemptSeq, { seq: att.seq })}</span>
                  </button>
                ))}
              </div>
            )}
            {attempts.length === 1 && attempt && (
              <span
                className="ui-split-cmp-att-badge"
                data-tone={attemptTone(attempt.state)}
                title={fmt(ui.attemptTitle, { index: 1, state: attemptStateText(attempt.state) })}
              >
                <UiSplitIcon
                  name={attemptIconKey(attempt.state)}
                  size={11}
                  spin={attempt.state === ATTEMPT_STATE.running}
                />
                <span>{fmt(cm.attemptSeq, { seq: attempt.seq })}</span>
              </span>
            )}
          </div>

          <div className="ui-split-cmp-actions">
            <div className="ui-split-cmp-mode" role="group" aria-label={cm.modeGroup}>
              <button
                type="button"
                className="ui-split-cmp-mode-btn"
                aria-pressed={mode === "single"}
                onClick={() => setMode("single")}
              >
                <UiSplitIcon name="maximize" size={13} />
                <span>{cm.singleMode}</span>
              </button>
              <button
                type="button"
                className="ui-split-cmp-mode-btn"
                aria-pressed={mode === "grid"}
                onClick={() => setMode("grid")}
              >
                <UiSplitIcon name="grid" size={13} />
                <span>{cm.gridMode}</span>
              </button>
            </div>
            <button
              type="button"
              className="ui-split-iconbtn ui-split-cmp-close"
              title={cm.closeTip}
              aria-label={cm.close}
              onClick={onClose}
            >
              <UiSplitIcon name="x" size={14} />
            </button>
          </div>
        </div>

        <div className="ui-split-cmp-body">
          {mode === "single" ? (
            <>
              <div className="ui-split-cmp-single">
                <button
                  type="button"
                  className="ui-split-cmp-nav"
                  title={cm.prevSlot}
                  aria-label={cm.prevSlot}
                  onClick={() => stepSlot(-1)}
                >
                  <UiSplitIcon name="chevronLeft" size={18} />
                </button>
                <div
                  className={`ui-split-cmp-stage${stageToneClass(currentSlot.key)}`}
                  data-slot={currentSlot.key}
                  data-problem={currentSlot.problem ? "true" : "false"}
                >
                  <CompareSlotMedia
                    slot={currentSlot}
                    crop={crop}
                    source={source}
                    emptyLabel={cm.emptySlot}
                  />
                  <span className="ui-split-cmp-stage-label">
                    <UiSplitIcon name={currentSlot.icon} size={12} />
                    <span>{currentSlot.label}</span>
                  </span>
                </div>
                <button
                  type="button"
                  className="ui-split-cmp-nav"
                  title={cm.nextSlot}
                  aria-label={cm.nextSlot}
                  onClick={() => stepSlot(1)}
                >
                  <UiSplitIcon name="chevronRight" size={18} />
                </button>
              </div>

              <div className="ui-split-cmp-foot">
                <div className="ui-split-cmp-tabs" role="group" aria-label={cm.slotGroup}>
                  {slots.map((s) => (
                    <button
                      key={s.key}
                      type="button"
                      className="ui-split-cmp-tab"
                      aria-pressed={s.key === activeSlot}
                      data-empty={s.variantId ? "false" : "true"}
                      onClick={() => setActiveSlot(s.key)}
                    >
                      <UiSplitIcon name={s.icon} size={12} />
                      <span>{s.label}</span>
                    </button>
                  ))}
                </div>
                <span className="ui-split-cmp-hint">
                  {currentIdx + 1}/{COMPARE_SLOTS.length} · {cm.shortcutsHint}
                </span>
              </div>
            </>
          ) : (
            <div className="ui-split-cmp-grid" data-mode="grid">
              {slots.map((s) => {
                const clickable = Boolean(s.variantId);
                return (
                  <div
                    key={s.key}
                    className="ui-split-cmp-card"
                    data-slot={s.key}
                    data-problem={s.problem ? "true" : "false"}
                  >
                    <div className="ui-split-cmp-card-head">
                      <UiSplitIcon name={s.icon} size={12} />
                      <span>{s.label}</span>
                    </div>
                    {clickable ? (
                      <button
                        type="button"
                        className={`ui-split-cmp-card-stage ui-split-cmp-card-btn${stageToneClass(s.key)}`}
                        title={cm.clickToSingle}
                        onClick={() => {
                          setActiveSlot(s.key);
                          setMode("single");
                        }}
                      >
                        <CompareSlotMedia slot={s} crop={crop} source={source} emptyLabel={cm.emptySlot} />
                      </button>
                    ) : (
                      <div className={`ui-split-cmp-card-stage${stageToneClass(s.key)}`}>
                        <CompareSlotMedia slot={s} crop={crop} source={source} emptyLabel={cm.emptySlot} />
                      </div>
                    )}
                  </div>
                );
              })}
            </div>
          )}
        </div>
      </div>
    </div>
  );

  return createPortal(modal, document.body);
}
