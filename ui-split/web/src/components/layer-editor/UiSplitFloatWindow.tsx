import { useCallback, useState } from "react";
import { LAYER_EDITOR } from "../../config/settings";
import { fmt } from "../../i18n/format";
import { useMessages } from "../../i18n/useMessages";
import type { TextParams } from "../../image/layerDoc";
import { UiSplitPanel } from "./panels/UiSplitPanel";
import type { UiSplitExpandReport } from "./panels/ui-split/UiSplitExtractForm";
import { jobStatusInfo } from "./panels/ui-split/uiSplitViewModel";
import type {
  UiSplitBatchItem,
  UiSplitBatchResultRow,
  UiSplitExtractExpand,
  UiSplitJobView,
  UiSplitTextRebuildParams,
} from "./useUiSplitJob";

const COLLAPSED_KEY = "sprite-pipeline.le-uisplit-collapsed.v1";

/** 收起偏好（localStorage 常驻，跨文档、跨重挂跟随用户）；读不到 = 展开。 */
function loadCollapsed(): boolean {
  try {
    return window.localStorage.getItem(COLLAPSED_KEY) === "1";
  } catch {
    return false;
  }
}

function saveCollapsed(v: boolean): void {
  try {
    window.localStorage.setItem(COLLAPSED_KEY, v ? "1" : "0");
  } catch {
    /* 存不下就算了：下次打开回到展开，不影响编辑 */
  }
}

/**
 * 拆 UI 浮窗：画布舞台左下角的独立窗口（与导航器同族：标题栏点击收起/展开）。
 * 不进右侧面板坞——坞要留给属性/图层等编辑面板，拆 UI 进度是 agent 作业的旁观窗。
 * 只在有拆 UI 作业时由 LayerEditor 挂载（**无空状态**——作业由宿主自动开工/agent 的
 * ui_split_start 驱动，开出来就是有内容的完整工单）。只读展示作业数据、只写选中态，
 * 不持有权威状态。
 */
export function UiSplitFloatWindow({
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
}: {
  job: UiSplitJobView;
  running: boolean;
  selectedElementId: string | null;
  onSelectElement: (elementId: string, elementName: string) => void;
  onStop: () => void;
  /** 用户手动抠图（转发给面板详情的抠图表单）。 */
  onExtract: (elementId: string, prompt: string, removePrompt: string, rebuildRemovals?: { elementId: string; removePrompt: string }[], expand?: UiSplitExtractExpand) => Promise<void>;
  /** 批量抠图（转发给面板的批量条）。 */
  onExtractBatch: (items: UiSplitBatchItem[]) => Promise<UiSplitBatchResultRow[]>;
  /** 外扩滑条数值上报（转发给面板的详情表单，画布预览用）。 */
  onExpandChange?: (report: UiSplitExpandReport | null) => void;
  /** 回采历史尝试（转发给面板详情的「采纳这次」）。 */
  onAdoptAttempt?: (elementId: string, seq: number) => Promise<void>;
  /** 普通文字元素：移除底图文字 → 采纳 → 重建文字图层。 */
  onRemoveAndRebuildText?: (elementId: string, params: UiSplitTextRebuildParams) => Promise<void>;
  /** 普通文字元素：仅重建文字图层（重试/微调）。 */
  onRebuildText?: (elementId: string, params: UiSplitTextRebuildParams) => Promise<void>;
  /** 画布草稿里已有的文字层属性（保留字体/描边等样式）。 */
  textPropsOf?: (elementId: string, elementName: string) => TextParams | null;
}) {
  const m = useMessages().layerEditor;
  const [collapsed, setCollapsedState] = useState(loadCollapsed);
  const setCollapsed = useCallback((v: boolean) => {
    setCollapsedState(v);
    saveCollapsed(v);
  }, []);

  const { done, total } = job.counts;
  return (
    <div
      className={`le-uisplit-float${collapsed ? " collapsed" : ""}`}
      style={{
        width: LAYER_EDITOR.uiSplit.floatWidthPx,
        maxHeight: `${LAYER_EDITOR.uiSplit.floatMaxHeightVh}vh`,
      }}
    >
      <button
        type="button"
        className="le-uisplit-head"
        title={collapsed ? m.uiSplitFloat.expand : m.uiSplitFloat.collapse}
        aria-expanded={!collapsed}
        onClick={() => setCollapsed(!collapsed)}
      >
        <span className="le-uisplit-title">{fmt(m.uiSplitFloat.title, { status: jobStatusInfo(job.status).label })}</span>
        <span>
          {done}/{total}
        </span>
        <span aria-hidden="true">{collapsed ? "▾" : "▴"}</span>
      </button>
      {!collapsed && (
        <div className="le-uisplit-body" style={{ overflowY: "auto" }}>
          <UiSplitPanel
            job={job}
            running={running}
            selectedElementId={selectedElementId}
            onSelectElement={onSelectElement}
            onStop={onStop}
            onExtract={onExtract}
            onExtractBatch={onExtractBatch}
            onExpandChange={onExpandChange}
            onAdoptAttempt={onAdoptAttempt}
            onRemoveAndRebuildText={onRemoveAndRebuildText}
            onRebuildText={onRebuildText}
            textPropsOf={textPropsOf}
          />
        </div>
      )}
    </div>
  );
}
