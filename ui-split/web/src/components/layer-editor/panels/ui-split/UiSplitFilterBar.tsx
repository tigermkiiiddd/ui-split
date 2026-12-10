import { useMessages } from "../../../../i18n/useMessages";
import { UiSplitIcon, type UiSplitIconName } from "./UiSplitIcon";
import { PANEL_FILTERS, type PanelFilter } from "./uiSplitViewModel";

const FILTER_ICON: Record<PanelFilter, UiSplitIconName> = {
  all: "list",
  todo: "circle",
  inflight: "loader",
  stale: "history",
  done: "check",
  abandoned: "x",
};

/** 筛选图标行（顶栏筛选钮展开后出现）。 */
export function UiSplitFilterBar({
  value,
  onChange,
}: {
  value: PanelFilter;
  onChange: (next: PanelFilter) => void;
}) {
  const m = useMessages();
  const ui = m.layerEditorPanels.uiSplit;
  return (
    <div className="ui-split-filters" role="group" aria-label={ui.header.filter}>
      {PANEL_FILTERS.map((f) => (
        <button
          key={f.key}
          type="button"
          className="ui-split-iconbtn"
          title={ui.filter[f.key]}
          aria-label={ui.filter[f.key]}
          aria-pressed={value === f.key}
          onClick={() => onChange(f.key)}
        >
          <UiSplitIcon name={FILTER_ICON[f.key]} size={13} />
        </button>
      ))}
    </div>
  );
}
