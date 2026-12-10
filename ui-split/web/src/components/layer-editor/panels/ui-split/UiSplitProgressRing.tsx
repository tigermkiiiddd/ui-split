import { LAYER_EDITOR } from "../../../../config/settings";
import { fmt } from "../../../../i18n/format";
import { useMessages } from "../../../../i18n/useMessages";
import { ringArcs, type Tone } from "./uiSplitViewModel";

const RING_R = 14;
const RING_C = 2 * Math.PI * RING_R;
const TONE_COLOR: Record<Tone, string> = {
  ok: "var(--ui-split-done)",
  wait: "var(--ui-split-wait)",
  run: "var(--ui-split-running)",
  bad: "var(--ui-split-abandoned)",
  idle: "var(--ui-split-todo)",
  lock: "var(--ui-split-locked)",
  discard: "var(--ui-split-discarded)",
  stop: "var(--ui-split-stopped)",
};

/**
 * 顶栏圆环进度：绿=已采用、黄=待判断、蓝=在抠，分母为总数。数字写在 title 里（悬停看）。
 * 弧段计算在 uiSplitViewModel.ringArcs（纯函数，有单测）。
 */
export function UiSplitProgressRing({
  total,
  done,
  wait,
  running,
}: {
  total: number;
  done: number;
  wait: number;
  running: number;
}) {
  const m = useMessages();
  const summary = fmt(m.layerEditorPanels.uiSplit.ring.summary, { done, wait, running, total });
  const arcs = ringArcs(
    total,
    [
      { tone: "ok", count: done },
      { tone: "wait", count: wait },
      { tone: "run", count: running },
    ],
    RING_C
  );
  const px = LAYER_EDITOR.uiSplit.progressRingPx;
  return (
    <svg
      width={px}
      height={px}
      viewBox="0 0 36 36"
      role="img"
      aria-label={summary}
    >
      <title>{summary}</title>
      <circle cx="18" cy="18" r={RING_R} fill="none" stroke="var(--ui-split-divider)" strokeWidth="4" />
      {arcs.map((a) => (
        <circle
          key={a.tone}
          cx="18"
          cy="18"
          r={RING_R}
          fill="none"
          stroke={TONE_COLOR[a.tone]}
          strokeWidth="4"
          strokeDasharray={a.dash}
          strokeDashoffset={a.offset}
          transform="rotate(-90 18 18)"
        />
      ))}
    </svg>
  );
}
