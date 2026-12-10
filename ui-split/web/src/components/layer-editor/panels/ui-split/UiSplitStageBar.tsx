import { Fragment } from "react";
import { UiSplitIcon, type UiSplitIconName } from "./UiSplitIcon";
import { LAYER_EDITOR } from "../../../../config/settings";
import { fmt } from "../../../../i18n/format";
import { useMessages } from "../../../../i18n/useMessages";
import { STAGE_ORDER, stageLabel, stageStatus, type StageKey } from "./uiSplitViewModel";

const STAGE_ICON: Record<StageKey, UiSplitIconName> = {
  list: "list",
  omission_check: "search",
  align: "crop",
  layering: "stack",
  cutout: "scissors",
  text: "typography",
  finish: "flag",
};

/**
 * 阶段条：七个圆形图标。做完 = 绿色实心，当前 = 蓝色描边，未到 = 灰色；悬停显示阶段名。
 * 当前阶段与已完成列表由后端给（stage / stagesDone），这里只画。
 */
export function UiSplitStageBar({ stage, stagesDone }: { stage: string; stagesDone: readonly string[] }) {
  const m = useMessages();
  const ui = m.layerEditorPanels.uiSplit;
  const px = LAYER_EDITOR.uiSplit.stageIconPx;
  return (
    <div className="ui-split-stages" role="list" aria-label={ui.stageGroupLabel}>
      {STAGE_ORDER.map((key, i) => {
        const status = stageStatus(stage, stagesDone, key);
        const prevDone = i > 0 && stageStatus(stage, stagesDone, STAGE_ORDER[i - 1]!) === "done";
        const stateText = status === "done" ? ui.stageState.done : status === "current" ? ui.stageState.current : ui.stageState.pending;
        return (
          <Fragment key={key}>
            {i > 0 && <span className={`ui-split-stage-bar${prevDone ? " done" : ""}`} />}
            <span
              role="listitem"
              className="ui-split-stage"
              data-status={status}
              title={stageLabel(key)}
              aria-label={fmt(ui.stageAria, { label: stageLabel(key), state: stateText })}
              style={{ width: px, height: px }}
            >
              <UiSplitIcon name={STAGE_ICON[key]} size={Math.round(px * 0.6)} />
            </span>
          </Fragment>
        );
      })}
    </div>
  );
}
