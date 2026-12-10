import type { KeyboardEvent } from "react";
import type { UiSplitElementView } from "../../useUiSplitJob";
import { LAYER_EDITOR } from "../../../../config/settings";
import { fmt } from "../../../../i18n/format";
import { msg } from "../../../../i18n/messages";
import { useMessages } from "../../../../i18n/useMessages";
import { UiSplitIcon, type UiSplitIconName } from "./UiSplitIcon";
import { BboxCrop, CutoutImage, EmptySlot } from "./UiSplitThumbs";
import { UiSplitAttemptDots } from "./UiSplitAttemptDots";
import {
  elementVisual,
  erasedNote,
  isTextElement,
  latestCutoutAttempt,
  refCropVariantId,
  staleNote,
  visualTone,
  type ElementVisual,
} from "./uiSplitViewModel";

const VISUAL_ICON: Partial<Record<ElementVisual, UiSplitIconName>> = {
  done: "check",
  wait: "eye",
  running: "loader",
  abandoned: "x",
  locked: "lock",
  stale: "history",
};

function visualTitle(e: UiSplitElementView, v: ElementVisual): string {
  const t = msg().layerEditorPanels.uiSplit.elementRow;
  switch (v) {
    case "done":
      return t.done;
    case "wait":
      return t.wait;
    case "running":
      return t.running;
    case "abandoned":
      return e.abandonReason ? fmt(t.abandonedReason, { reason: e.abandonReason }) : t.abandoned;
    case "locked":
      return fmt(t.locked, { blockers: e.blockedBy.join(msg().layerEditorPanels.uiSplit.listSeparator) });
    case "stale":
      return fmt(t.stale, { note: staleNote(e) ?? "" });
    case "todo":
      return t.todo;
  }
}

/**
 * 一行一个元素：参照裁片（后端 refVariantId：有尝试取最近输入、无尝试取当前底图）→ 抠图结果（棋盘格底，外框颜色跟状态）→ 名字 → 文字 T 图标 → 被抹角标 → 尝试圆点 → 状态圆标。
 * 点行切换展开（展开详情由面板渲染在本行下方）；selected = 画布上选中的就是它。
 */
export function UiSplitElementRow({
  element: e,
  source,
  expanded,
  selected,
  onToggle,
}: {
  element: UiSplitElementView;
  source: { variantId: string; width: number; height: number };
  expanded: boolean;
  selected: boolean;
  onToggle: () => void;
}) {
  const m = useMessages();
  const thumb = LAYER_EDITOR.uiSplit.rowThumbPx;
  const badge = LAYER_EDITOR.uiSplit.stateBadgePx;
  const visual = elementVisual(e);
  const tone = visualTone(visual);
  const cut = latestCutoutAttempt(e.attempts);
  const erased = erasedNote(e);
  const icon = VISUAL_ICON[visual];
  const title = visualTitle(e, visual);

  const onKeyDown = (ev: KeyboardEvent<HTMLDivElement>) => {
    if (ev.key === "Enter" || ev.key === " ") {
      ev.preventDefault();
      onToggle();
    }
  };

  return (
    <div
      role="button"
      tabIndex={0}
      className="ui-split-row"
      aria-expanded={expanded}
      data-selected={selected || expanded ? "true" : "false"}
      data-locked={visual === "locked" ? "true" : "false"}
      title={`${e.name} · ${title}`}
      onClick={onToggle}
      onKeyDown={onKeyDown}
    >
      <div className="ui-split-thumb" style={{ width: thumb, height: thumb }} data-kind="source">
        <BboxCrop variantId={refCropVariantId(e, null)} bbox={e.bbox} image={source} sizePx={thumb} />
      </div>
      <span className="ui-split-arrow">
        <UiSplitIcon name="arrow" size={12} />
      </span>
      <div
        className="ui-split-thumb ui-split-checker"
        style={{ width: thumb, height: thumb }}
        data-tone={tone}
        data-kind="cutout"
      >
        {cut?.variantId ? (
          <CutoutImage variantId={cut.variantId} fetchPx={LAYER_EDITOR.uiSplit.cutoutFetchPx} />
        ) : (
          <EmptySlot sizePx={thumb} />
        )}
      </div>
      <span className="ui-split-name">{e.name}</span>
      {isTextElement(e.category) && (
        <span className="ui-split-kind" title={m.layerEditorPanels.uiSplit.elementRow.textElement}>
          <UiSplitIcon name="typography" size={13} />
        </span>
      )}
      {erased && (
        <span className="ui-split-tone" data-tone="wait" title={erased} aria-label={erased}>
          <UiSplitIcon name="eraser" size={12} />
        </span>
      )}
      <UiSplitAttemptDots attempts={e.attempts} />
      <span
        className="ui-split-badge"
        data-tone={tone}
        data-visual={visual}
        style={{ width: badge, height: badge }}
        title={title}
        aria-label={title}
      >
        {icon ? <UiSplitIcon name={icon} size={Math.round(badge * 0.7)} spin={visual === "running"} /> : null}
      </span>
    </div>
  );
}
