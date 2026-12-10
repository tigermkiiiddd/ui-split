import { useState } from "react";
import { LAYER_EDITOR } from "../../../../config/settings";
import { fmt } from "../../../../i18n/format";
import { useMessages } from "../../../../i18n/useMessages";
import type { UiSplitJobAttemptView } from "../../useUiSplitJob";
import { UiSplitIcon } from "./UiSplitIcon";
import { BboxCrop, CutoutImage, EmptySlot } from "./UiSplitThumbs";
import type { Tone } from "./uiSplitViewModel";

function jobAttemptStatus(a: UiSplitJobAttemptView): { labelKey: "adopted" | "waiting" | "running" | "failed" | "unknown"; tone: Tone; spin?: boolean } {
  if (a.adopted) return { labelKey: "adopted", tone: "ok" };
  const st = a.lastTask?.status;
  if (st === "done") return { labelKey: "waiting", tone: "wait" };
  if (st === "running" || st === "queued" || st === "downloading") return { labelKey: "running", tone: "run", spin: true };
  if (st === "failed" || st === "cancelled" || st === "not_found") return { labelKey: "failed", tone: "bad" };
  return { labelKey: "unknown", tone: "idle" };
}

/**
 * 作业级底图修补尝试（jobAttempts：bbox 局部移除/编辑、整体提取）：
 * 展示产物缩略图、状态，并为「已完成但未采用」的尝试提供「采纳」按钮（走 POST /api/ui-split/applyTask）。
 */
export function UiSplitJobAttempts({
  attempts,
  source,
  running,
  onApplyTask,
}: {
  attempts: readonly UiSplitJobAttemptView[];
  source: { variantId: string; width: number; height: number };
  running: boolean;
  onApplyTask?: (taskId: string) => Promise<void>;
}) {
  const m = useMessages();
  const t = m.layerEditorPanels.uiSplit.jobAttempts;
  const [busyTaskId, setBusyTaskId] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  if (attempts.length === 0) return null;

  const pendingCount = attempts.filter((a) => !a.adopted && a.lastTask?.status === "done").length;
  const thumb = LAYER_EDITOR.uiSplit.rowThumbPx;

  const apply = async (taskId: string) => {
    if (!onApplyTask || busyTaskId) return;
    setBusyTaskId(taskId);
    setError(null);
    try {
      await onApplyTask(taskId);
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      setBusyTaskId(null);
    }
  };

  return (
    <div className="ui-split-job-attempts" role="region" aria-label={t.regionLabel}>
      <div className="ui-split-job-attempts-head">
        <span>{fmt(t.title, { total: attempts.length })}</span>
        {pendingCount > 0 && (
          <span className="ui-split-job-attempts-pending" data-tone="wait">
            {fmt(t.pendingCount, { count: pendingCount })}
          </span>
        )}
      </div>
      <div className="ui-split-job-attempts-list">
        {attempts.map((a) => {
          const st = jobAttemptStatus(a);
          const resultVar = a.lastTask?.resultVariantIds?.[0] ?? null;
          const previewVar = resultVar ?? a.sourceVariantId;
          const canAdopt = running && !a.adopted && a.lastTask?.status === "done" && Boolean(a.taskId) && Boolean(onApplyTask);
          const label = a.note || a.op;
          const rectText = a.rect ? `${a.rect.x},${a.rect.y} ${a.rect.w}×${a.rect.h}` : "";
          const tip = a.lastTask?.error ? `${label} · ${a.lastTask.error}` : `${label}${rectText ? ` (${rectText})` : ""}`;
          return (
            <div key={`${a.seq}-${a.taskId ?? "none"}`} className="ui-split-job-attempt-row" title={tip}>
              <div className="ui-split-thumb" style={{ width: thumb, height: thumb }} data-tone={st.tone}>
                {previewVar && a.rect ? (
                  <BboxCrop variantId={previewVar} bbox={a.rect} image={source} sizePx={thumb} />
                ) : previewVar ? (
                  <CutoutImage variantId={previewVar} fetchPx={LAYER_EDITOR.uiSplit.cutoutFetchPx} />
                ) : (
                  <EmptySlot sizePx={thumb} tone={st.tone === "bad" ? "bad" : undefined} />
                )}
              </div>
              <div className="ui-split-job-attempt-meta">
                <span className="ui-split-job-attempt-note">{label}</span>
                <span className="ui-split-job-attempt-sub">
                  {[a.taskId, rectText].filter(Boolean).join(" · ")}
                </span>
              </div>
              <span className="ui-split-job-attempt-state" data-tone={st.tone}>
                {st.spin && <UiSplitIcon name="loader" size={11} spin />}
                {t.states[st.labelKey]}
              </span>
              {canAdopt && a.taskId && (
                <button
                  type="button"
                  className="ui-split-job-attempt-apply"
                  disabled={busyTaskId !== null}
                  title={t.applyTip}
                  onClick={() => void apply(a.taskId!)}
                >
                  {busyTaskId === a.taskId ? t.applying : t.apply}
                </button>
              )}
            </div>
          );
        })}
      </div>
      {error && (
        <div className="ui-split-extract-error" role="alert">
          {error}
        </div>
      )}
    </div>
  );
}
