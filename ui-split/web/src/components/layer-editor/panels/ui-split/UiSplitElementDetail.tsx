import { useState, type ReactNode } from "react";
import type { TextParams } from "../../../../image/layerDoc";
import type { UiSplitAttemptView, UiSplitElementView, UiSplitExtractExpand, UiSplitTextRebuildParams } from "../../useUiSplitJob";
import { LAYER_EDITOR } from "../../../../config/settings";
import { fmt } from "../../../../i18n/format";
import { msg } from "../../../../i18n/messages";
import { useMessages } from "../../../../i18n/useMessages";
import { UiSplitCompareModal, type CompareSlotKey } from "./UiSplitCompareModal";
import { UiSplitIcon, type UiSplitIconName } from "./UiSplitIcon";
import { BboxCrop, CutoutImage, EmptySlot } from "./UiSplitThumbs";
import { UiSplitExtractForm, type UiSplitExpandReport } from "./UiSplitExtractForm";
import { UiSplitTextForm } from "./UiSplitTextForm";
import { draftOf, type ExtractDraft, type ExtractDrafts } from "./extractDrafts";
import { ATTEMPT_STATE, attemptIconKey, attemptStateText, attemptTone, refCropVariantId } from "./uiSplitViewModel";

/** 格左上角的小图标标签（四格各自是什么画面）。 */
function CellTag({ name }: { name: UiSplitIconName }) {
  return (
    <span className="ui-split-cell-tag" aria-hidden="true">
      <UiSplitIcon name={name} size={11} />
    </span>
  );
}

/** 四格对比中的单格：有图 = 可点击放大（button），空槽 = 不可点（div）。 */
function CompareThumbCell({
  slot,
  icon,
  label,
  zoomTip,
  sizePx,
  extraClass,
  clickable,
  problem,
  onOpen,
  children,
}: {
  slot: CompareSlotKey;
  icon: UiSplitIconName;
  label: string;
  zoomTip: string;
  sizePx: number;
  extraClass?: string;
  clickable: boolean;
  problem?: boolean;
  onOpen: (slot: CompareSlotKey) => void;
  children: ReactNode;
}) {
  const cls = `ui-split-cell${clickable ? " ui-split-cell-btn" : ""}${extraClass ? ` ${extraClass}` : ""}`;
  if (clickable) {
    return (
      <button
        type="button"
        className={cls}
        style={{ width: sizePx, height: sizePx }}
        title={zoomTip}
        aria-label={zoomTip}
        data-slot={slot}
        data-problem={problem ? "true" : "false"}
        onClick={() => onOpen(slot)}
      >
        {children}
        <CellTag name={icon} />
      </button>
    );
  }
  return (
    <div
      className={cls}
      style={{ width: sizePx, height: sizePx }}
      title={label}
      data-slot={slot}
      data-problem={problem ? "true" : "false"}
    >
      {children}
      <CellTag name={icon} />
    </div>
  );
}

function promptTip(a: UiSplitAttemptView | null): string {
  const t = msg().layerEditorPanels.uiSplit.elementDetail;
  if (!a) return t.noAttempt;
  return fmt(t.promptTip, { cutout: a.cutoutPrompt ?? t.noRecord, remove: a.removePrompt ?? t.noRecord });
}

/**
 * 展开详情：四格真实画面（参照裁片 / 抠图结果 / 透明通道 / 这次移除后的底图）+ 尝试小方块（切换哪次）+ 提示词 + 定位到画布。
 * 第一格：选中的尝试有输入记录 = 那次送进工作流的输入图，否则 = 元素的 refVariantId（见 refCropVariantId）。
 * 尝试默认取最近一次；没有产物的格显示空槽，本次尝试「失败」时该格加红框（事实标注，不做好坏判断）。
 */
export function UiSplitElementDetail({
  element: e,
  source,
  attemptPick,
  onPickAttempt,
  onLocate,
  onAdoptAttempt,
  onExtract,
  onRemoveAndRebuildText,
  onRebuildText,
  screenId,
  existingText,
  underlayDoneNames,
  drafts,
  onDraftChange,
  onExpandChange,
}: {
  element: UiSplitElementView;
  source: { variantId: string; width: number; height: number };
  /** 选中的尝试下标；null = 最近一次。 */
  attemptPick: number | null;
  onPickAttempt: (index: number) => void;
  onLocate: () => void;
  /** 回采历史尝试：把选中的那次的抠图层与移除底图重新采纳（「被新尝试替换」状态的尝试可用）。 */
  onAdoptAttempt?: (elementId: string, seq: number) => Promise<void>;
  /** 用户手动抠图（作业进行中才传；缺省 = 不给抠图表单）。 */
  onExtract?: (elementId: string, prompt: string, removePrompt: string, rebuildRemovals?: { elementId: string; removePrompt: string }[], expand?: UiSplitExtractExpand) => Promise<void>;
  /** 普通文字元素：移除底图文字 → 采纳 → 重建文字图层。 */
  onRemoveAndRebuildText?: (elementId: string, params: UiSplitTextRebuildParams) => Promise<void>;
  /** 普通文字元素：仅重建文字图层（重试/微调）。 */
  onRebuildText?: (elementId: string, params: UiSplitTextRebuildParams) => Promise<void>;
  screenId?: string;
  existingText?: TextParams | null;
  underlayDoneNames?: string[];
  /** 抠图表单的提示词草稿（面板持有，批量抠图共用）。 */
  drafts: ExtractDrafts;
  onDraftChange: (elementId: string, next: ExtractDraft) => void;
  /** 外扩滑条数值上报（画布预览用）。 */
  onExpandChange?: (report: UiSplitExpandReport | null) => void;
}) {
  const m = useMessages();
  const ui = m.layerEditorPanels.uiSplit;
  const d = ui.elementDetail;
  const cell = LAYER_EDITOR.uiSplit.detailCellPx;
  const chip = LAYER_EDITOR.uiSplit.attemptChipPx;
  const attempts = e.attempts;
  const index = attempts.length === 0 ? -1 : Math.min(attemptPick ?? attempts.length - 1, attempts.length - 1);
  const a = index >= 0 ? attempts[index]! : null;
  const failed = a?.state === ATTEMPT_STATE.failed;
  const refVar = refCropVariantId(e, a);
  const [compareSlot, setCompareSlot] = useState<CompareSlotKey | null>(null);

  return (
    <div className="ui-split-detail">
      <div className="ui-split-cmp" style={{ gridTemplateColumns: `repeat(4, ${cell}px)` }}>
        <CompareThumbCell
          slot="ref"
          icon="photo"
          label={d.refCrop}
          zoomTip={fmt(d.clickToZoom, { label: d.refCrop })}
          sizePx={cell}
          clickable={refVar != null}
          onOpen={setCompareSlot}
        >
          <BboxCrop variantId={refVar} bbox={e.bbox} image={source} sizePx={cell} />
        </CompareThumbCell>
        <CompareThumbCell
          slot="cutout"
          icon="scissors"
          label={d.cutoutResult}
          zoomTip={fmt(d.clickToZoom, { label: d.cutoutResult })}
          sizePx={cell}
          extraClass="ui-split-checker"
          clickable={Boolean(a?.variantId)}
          problem={failed && !a?.variantId}
          onOpen={setCompareSlot}
        >
          {a?.variantId ? (
            <CutoutImage variantId={a.variantId} fetchPx={LAYER_EDITOR.uiSplit.cutoutFetchPx} />
          ) : (
            <EmptySlot sizePx={cell} tone={failed ? "bad" : undefined} />
          )}
        </CompareThumbCell>
        <CompareThumbCell
          slot="alpha"
          icon="contrast"
          label={d.alpha}
          zoomTip={fmt(d.clickToZoom, { label: d.alpha })}
          sizePx={cell}
          extraClass="ui-split-alpha"
          clickable={Boolean(a?.variantId)}
          onOpen={setCompareSlot}
        >
          {a?.variantId ? (
            <CutoutImage variantId={a.variantId} fetchPx={LAYER_EDITOR.uiSplit.cutoutFetchPx} alpha />
          ) : (
            <EmptySlot sizePx={cell} tone={failed ? "bad" : undefined} />
          )}
        </CompareThumbCell>
        <CompareThumbCell
          slot="removal"
          icon="eraser"
          label={d.removalResult}
          zoomTip={fmt(d.clickToZoom, { label: d.removalResult })}
          sizePx={cell}
          clickable={Boolean(a?.removalVariantId)}
          problem={failed && !a?.removalVariantId}
          onOpen={setCompareSlot}
        >
          {a?.removalVariantId ? (
            <BboxCrop variantId={a.removalVariantId} bbox={e.bbox} image={source} sizePx={cell} />
          ) : (
            <EmptySlot sizePx={cell} tone={failed ? "bad" : undefined} />
          )}
        </CompareThumbCell>
      </div>
      <div className="ui-split-att">
        {attempts.map((att, i) => (
          <button
            key={att.seq}
            type="button"
            className="ui-split-chip"
            data-tone={attemptTone(att.state)}
            aria-pressed={i === index}
            title={fmt(ui.attemptTitle, { index: i + 1, state: attemptStateText(att.state) })}
            aria-label={fmt(ui.attemptTitle, { index: i + 1, state: attemptStateText(att.state) })}
            style={{ width: chip, height: chip }}
            onClick={() => onPickAttempt(i)}
          >
            <UiSplitIcon name={attemptIconKey(att.state)} size={12} spin={att.state === ATTEMPT_STATE.running} />
          </button>
        ))}
        {a && (
          <span className="ui-split-tip" title={promptTip(a)} aria-label={promptTip(a)}>
            <UiSplitIcon name="quote" size={14} />
          </span>
        )}
        <span className="ui-split-spacer" />
        {a && a.state === ATTEMPT_STATE.replaced && onAdoptAttempt && (
          <button
            type="button"
            className="ui-split-iconbtn"
            title={d.adoptThis}
            aria-label={d.adoptThis}
            onClick={() => void onAdoptAttempt(e.id, a.seq)}
          >
            <UiSplitIcon name="check" size={14} />
          </button>
        )}
        <button type="button" className="ui-split-iconbtn" title={d.locate} aria-label={d.locate} onClick={onLocate}>
          <UiSplitIcon name="focus" size={14} />
        </button>
      </div>
      {onExtract && e.state !== "abandoned" && (
        e.extractable ? (
          <UiSplitExtractForm
            element={e}
            value={draftOf(e, drafts, a)}
            onChange={(next) => onDraftChange(e.id, next)}
            onExtract={onExtract}
            onExpandChange={onExpandChange}
            shownAttempt={a}
          />
        ) : onRemoveAndRebuildText ? (
          <UiSplitTextForm
            element={e}
            screenId={screenId}
            existingText={existingText}
            underlayDoneNames={underlayDoneNames}
            onRemoveAndRebuildText={onRemoveAndRebuildText}
            onRebuildText={onRebuildText}
          />
        ) : (
          <div className="ui-split-extract-note">{d.noExtractText}</div>
        )
      )}
      {compareSlot && (
        <UiSplitCompareModal
          element={e}
          source={source}
          attemptIndex={index}
          onPickAttempt={onPickAttempt}
          initialSlot={compareSlot}
          onClose={() => setCompareSlot(null)}
        />
      )}
    </div>
  );
}
