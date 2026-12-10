import type { UiSplitJobView } from "../../useUiSplitJob";
import { useMessages } from "../../../../i18n/useMessages";

/** 操作记录（原始 log，最近 6 条，倒序）。点顶栏「操作记录」钮才显示，默认收起。 */
export function UiSplitLogList({ entries }: { entries: UiSplitJobView["log"] }) {
  const m = useMessages();
  if (entries.length === 0) return <div className="ui-split-log ui-split-muted">{m.layerEditorPanels.uiSplit.log.empty}</div>;
  return (
    <div className="ui-split-log">
      {entries
        .slice(-6)
        .reverse()
        .map((entry, i) => (
          <div key={`${entry.at}-${i}`} className="ui-split-log-line">
            {entry.op}
            {entry.elementId ? ` · ${entry.elementId}` : ""} · {entry.note}
          </div>
        ))}
    </div>
  );
}
