import type { UiSplitJobView } from "../../useUiSplitJob";
import { useMessages } from "../../../../i18n/useMessages";
import { UiSplitIcon, type UiSplitIconName } from "./UiSplitIcon";
import { UiSplitProgressRing } from "./UiSplitProgressRing";
import { countVisuals, jobStatusInfo, routeInfo, type JobStatusKey } from "./uiSplitViewModel";

const STATUS_ICON: Record<JobStatusKey, UiSplitIconName> = {
  running: "loader",
  done: "check",
  stopped: "pause",
  discarded: "ban",
  idle: "circle",
  unknown: "circle",
};

/**
 * 拆 UI 顶栏：圆环进度 + 已完成/总数 + 作业状态图标 + 线路图标 + 筛选/操作记录/停止 三个图标钮。
 * 只读展示后端给的计数与状态；不做好坏判断。
 *
 * **元素框显隐不在这里**（2026-11-29 定稿）：它归编辑器顶部栏中段的「元素框」开关。
 * 同一个动作不在两个地方各摆一个入口（AGENTS.md §18），这里的 👁 按钮已撤除。
 */
export function UiSplitHeader({
  job,
  running,
  filterOpen,
  onToggleFilter,
  logOpen,
  onToggleLog,
  onStop,
}: {
  job: UiSplitJobView;
  running: boolean;
  filterOpen: boolean;
  onToggleFilter: () => void;
  logOpen: boolean;
  onToggleLog: () => void;
  onStop: () => void;
}) {
  const m = useMessages();
  const h = m.layerEditorPanels.uiSplit.header;
  const v = countVisuals(job.elements);
  const status = jobStatusInfo(job.status);
  const route = routeInfo(job.route);
  const iconPx = 15;

  return (
    <div className="ui-split-head">
      <UiSplitProgressRing total={job.counts.total} done={v.done} wait={v.wait} running={v.running} />
      <span className="ui-split-count" title={h.countTip}>
        {job.counts.done}/{job.counts.total}
      </span>
      <span
        className="ui-split-tone"
        data-tone={status.tone}
        title={status.label}
        aria-label={status.label}
        style={{ display: "inline-flex" }}
      >
        <UiSplitIcon name={STATUS_ICON[status.key]} size={iconPx} spin={status.key === "running"} />
      </span>
      <span
        className="ui-split-tone"
        data-tone={route.tone}
        title={route.title}
        aria-label={route.title}
        style={{ display: "inline-flex" }}
      >
        <UiSplitIcon name="cpu" size={iconPx} />
      </span>
      <span className="ui-split-spacer" />
      <button
        type="button"
        className="ui-split-iconbtn"
        title={h.filter}
        aria-label={h.filter}
        aria-pressed={filterOpen}
        onClick={onToggleFilter}
      >
        <UiSplitIcon name="filter" size={14} />
      </button>
      <button
        type="button"
        className="ui-split-iconbtn"
        title={h.log}
        aria-label={h.log}
        aria-pressed={logOpen}
        onClick={onToggleLog}
      >
        <UiSplitIcon name="history" size={14} />
      </button>
      {running && (
        <button
          type="button"
          className="ui-split-iconbtn"
          data-tone="bad"
          title={h.stop}
          aria-label={h.stop}
          onClick={onStop}
        >
          <UiSplitIcon name="stop" size={12} />
        </button>
      )}
    </div>
  );
}
