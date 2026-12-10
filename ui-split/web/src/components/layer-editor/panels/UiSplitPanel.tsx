import { Fragment, useMemo } from "react";
import type { TextParams } from "../../../image/layerDoc";
import type {
  UiSplitBatchItem,
  UiSplitBatchResultRow,
  UiSplitExtractExpand,
  UiSplitJobView,
  UiSplitTextRebuildParams,
} from "../useUiSplitJob";
import { UiSplitBatchBar } from "./ui-split/UiSplitBatchBar";
import { batchItemsOf } from "./ui-split/extractDrafts";
import { UiSplitHeader } from "./ui-split/UiSplitHeader";
import { UiSplitFilterBar } from "./ui-split/UiSplitFilterBar";
import { UiSplitStageBar } from "./ui-split/UiSplitStageBar";
import { UiSplitElementRow } from "./ui-split/UiSplitElementRow";
import { UiSplitElementDetail } from "./ui-split/UiSplitElementDetail";
import type { UiSplitExpandReport } from "./ui-split/UiSplitExtractForm";
import { UiSplitLogList } from "./ui-split/UiSplitLogList";
import { UiSplitRestoreNotice } from "./ui-split/UiSplitRestoreNotice";
import { useUiSplitPanelView } from "./ui-split/useUiSplitPanelView";
import { filterElements, sortTopFirst } from "./ui-split/uiSplitViewModel";

/**
 * 拆 UI 面板内容（G 包）：顶栏（圆环进度 / 线路 / 筛选 / 操作记录 / 停止）→ 阶段条 → 一行一个元素（点行就地展开详情）。
 * 由 UiSplitFloatWindow 装进画布浮窗；数据由 useUiSplitJob 提供（uisplit 事件回源，不轮询）。
 * 面板只显示后端给的事实，不做好坏判断；不做只读门禁：作业进行中编辑器照常可编辑。
 * 组装层：展示拆在 ./ui-split/，界面状态在 useUiSplitPanelView，图形映射与纯函数在 uiSplitViewModel。
 */
export function UiSplitPanel(props: {
  job: UiSplitJobView | null;
  running: boolean;
  selectedElementId: string | null;
  onSelectElement: (elementId: string, elementName: string) => void;
  onStop: () => void;
  /** 用户手动抠图（作业进行中才传；缺省 = 详情里不给抠图表单）。 */
  onExtract?: (elementId: string, prompt: string, removePrompt: string, rebuildRemovals?: { elementId: string; removePrompt: string }[], expand?: UiSplitExtractExpand) => Promise<void>;
  /** 批量抠图（作业进行中才传）。 */
  onExtractBatch?: (items: UiSplitBatchItem[]) => Promise<UiSplitBatchResultRow[]>;
  /** 展开详情的外扩滑条数值上报（画布预览用）。 */
  onExpandChange?: (report: UiSplitExpandReport | null) => void;
  /** 回采历史尝试（「被新尝试替换」状态的尝试重新采纳：换图层 + 底图贴回）。 */
  onAdoptAttempt?: (elementId: string, seq: number) => Promise<void>;
  /** 普通文字元素：移除底图文字 → 采纳 → 重建文字图层。 */
  onRemoveAndRebuildText?: (elementId: string, params: UiSplitTextRebuildParams) => Promise<void>;
  /** 普通文字元素：仅重建文字图层（重试/微调）。 */
  onRebuildText?: (elementId: string, params: UiSplitTextRebuildParams) => Promise<void>;
  /** 画布草稿里已有的文字层属性（按元素名或元素 id 匹配），用于保留既有字体/描边等样式。 */
  textPropsOf?: (elementId: string, elementName: string) => TextParams | null;
}) {
  const {
    job,
    running,
    selectedElementId,
    onSelectElement,
    onStop,
    onExtract,
    onExtractBatch,
    onExpandChange,
    onAdoptAttempt,
    onRemoveAndRebuildText,
    onRebuildText,
    textPropsOf,
  } = props;
  const view = useUiSplitPanelView();

  const elements = useMemo(
    () => (job ? filterElements(sortTopFirst(job.elements), view.filter) : []),
    [job, view.filter]
  );

  const batchItems = useMemo(() => (job ? batchItemsOf(job.elements, view.drafts) : []), [job, view.drafts]);

  if (!job) return null;
  const nameOf = (id: string) => job.elements.find((x) => x.id === id)?.name ?? id;

  return (
    <div className="ui-split-panel">
      <UiSplitHeader
        job={job}
        running={running}
        filterOpen={view.filterOpen}
        onToggleFilter={view.toggleFilterOpen}
        logOpen={view.logOpen}
        onToggleLog={view.toggleLog}
        onStop={onStop}
      />
      <UiSplitRestoreNotice restoredAt={job.workingBaseRestoredAt} />
      {view.filterOpen && <UiSplitFilterBar value={view.filter} onChange={view.setFilter} />}
      <UiSplitStageBar stage={job.stage} stagesDone={job.stagesDone} />
      {running && onExtractBatch && <UiSplitBatchBar items={batchItems} nameOf={nameOf} onSubmit={onExtractBatch} />}
      <div className="ui-split-list">
        {elements.map((e) => {
          const expanded = view.expandedId === e.id;
          return (
            <Fragment key={e.id}>
              <UiSplitElementRow
                element={e}
                source={job.source}
                expanded={expanded}
                selected={selectedElementId === e.id}
                onToggle={() => view.toggleExpanded(e.id)}
              />
              {expanded && (
                <UiSplitElementDetail
                  element={e}
                  source={job.source}
                  attemptPick={view.attemptPick}
                  onPickAttempt={view.pickAttempt}
                  onLocate={() => onSelectElement(e.id, e.name)}
                  onAdoptAttempt={onAdoptAttempt}
                  onExtract={running ? onExtract : undefined}
                  onRemoveAndRebuildText={running ? onRemoveAndRebuildText : undefined}
                  onRebuildText={running ? onRebuildText : undefined}
                  screenId={job.screenId}
                  existingText={textPropsOf ? textPropsOf(e.id, e.name) : null}
                  underlayDoneNames={job.elements
                    .filter(
                      (u) =>
                        u.id !== e.id &&
                        u.z < e.z &&
                        u.state === "done" &&
                        u.bbox.x < e.bbox.x + e.bbox.w &&
                        u.bbox.x + u.bbox.w > e.bbox.x &&
                        u.bbox.y < e.bbox.y + e.bbox.h &&
                        u.bbox.y + u.bbox.h > e.bbox.y
                    )
                    .map((u) => u.name)}
                  drafts={view.drafts}
                  onDraftChange={view.setDraft}
                  onExpandChange={onExpandChange}
                />
              )}
            </Fragment>
          );
        })}
      </div>
      {view.logOpen && <UiSplitLogList entries={job.log} />}
    </div>
  );
}
