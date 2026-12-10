import { fmt } from "../../i18n/format";
import { useMessages } from "../../i18n/useMessages";
import type { SizeUnit } from "../../image/imageSize";
import type { SizeDraft } from "./useSizeDraft";

/**
 * 尺寸输入行（画布大小 / 图像大小共用）：单位切换、宽、高、约束比例。
 * 状态全在 useSizeDraft 里，这里只负责展示与把输入交给草稿。
 */
export function SizeFields({
  draft,
  showLock,
  min,
  max,
  currentLabel,
}: {
  draft: SizeDraft;
  showLock: boolean;
  min: number;
  max: number;
  currentLabel: string;
}) {
  const m = useMessages().layerEditor;
  const pct = draft.unit === "percent";
  const unitWord = pct ? "%" : m.sizeFields.px;
  return (
    <div className="le-size-fields">
      <label className="le-label">
        {m.sizeFields.unit}
        <select
          className="le-select"
          aria-label={m.sizeFields.unitAria}
          value={draft.unit}
          onChange={(e) => draft.setUnit(e.target.value as SizeUnit)}
        >
          <option value="px">{m.sizeFields.px}</option>
          <option value="percent">{m.sizeFields.percent}</option>
        </select>
      </label>
      <label className="le-label">
        {fmt(m.sizeFields.width, { unit: unitWord })}
        <input
          type="number"
          className="le-num"
          autoFocus
          min={pct ? undefined : min}
          max={pct ? undefined : max}
          step={pct ? "any" : 1}
          value={draft.wText}
          onChange={(e) => draft.setWText(e.target.value)}
        />
      </label>
      <label className="le-label">
        {fmt(m.sizeFields.height, { unit: unitWord })}
        <input
          type="number"
          className="le-num"
          min={pct ? undefined : min}
          max={pct ? undefined : max}
          step={pct ? "any" : 1}
          value={draft.hText}
          onChange={(e) => draft.setHText(e.target.value)}
        />
      </label>
      {showLock && (
        <label className="le-label le-size-lock">
          <input type="checkbox" checked={draft.lock} onChange={(e) => draft.setLock(e.target.checked)} />
          {m.sizeFields.lockRatio}
        </label>
      )}
      <span className="le-label">{currentLabel}</span>
    </div>
  );
}
