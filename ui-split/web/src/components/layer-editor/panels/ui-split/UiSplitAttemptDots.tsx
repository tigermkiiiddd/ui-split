import type { UiSplitAttemptView } from "../../useUiSplitJob";
import { LAYER_EDITOR } from "../../../../config/settings";
import { fmt } from "../../../../i18n/format";
import { useMessages } from "../../../../i18n/useMessages";
import { attemptStateText, attemptTone } from "./uiSplitViewModel";

/** 尝试小圆点：每次尝试一个，颜色 = 那次的派生状态。 */
export function UiSplitAttemptDots({ attempts }: { attempts: readonly UiSplitAttemptView[] }) {
  const m = useMessages();
  const px = LAYER_EDITOR.uiSplit.attemptDotPx;
  if (attempts.length === 0) return null;
  return (
    <span className="ui-split-dots">
      {attempts.map((a, i) => (
        <span
          key={a.seq}
          className="ui-split-dot"
          data-tone={attemptTone(a.state)}
          style={{ width: px, height: px }}
          title={fmt(m.layerEditorPanels.uiSplit.attemptTitle, { index: i + 1, state: attemptStateText(a.state) })}
        />
      ))}
    </span>
  );
}
