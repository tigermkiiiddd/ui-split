import { useState } from "react";
import { LAYER_EDITOR } from "../../../../config/settings";
import { variantImageUrl } from "../ui-split/uiSplitViewModel";
import { fmt } from "../../../../i18n/format";
import { useMessages } from "../../../../i18n/useMessages";
import type { PendingCandidate } from "./pendingCandidates";

/**
 * 图层面板里的「待审」组：拆 UI 抠出但还没采用的候选。与正式图层隔开，只读——
 * 不能选中、不能拖动、不能做像素编辑；显隐开关只是界面状态（不落后端）。
 * 候选为空时整组不出现。
 */
export function PendingCandidatesGroup({
  candidates,
  visible,
  onToggleVisible,
  onReview,
}: {
  candidates: PendingCandidate[];
  visible: boolean;
  onToggleVisible: () => void;
  /** 用户审批：采用 / 驳回（规则全在后端，失败抛原因）。缺省 = 只读（作业不在进行中时不给审批）。 */
  onReview?: (action: "approve" | "reject", c: PendingCandidate) => Promise<void>;
}) {
  const m = useMessages();
  const g = m.layerEditorPanels.pendingGroup;
  // 列表默认折叠（只占一行），点标题展开；画布叠加的显隐与折叠无关（用户：「显示在图片视图区…这里应该折叠 不要占太多空间」）
  const [expanded, setExpanded] = useState(false);
  // 正在审批的行（防连点）与最近一次失败原因（后端给的，如实显示）
  const [busyKey, setBusyKey] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  if (candidates.length === 0) return null;
  const review = async (action: "approve" | "reject", c: PendingCandidate) => {
    if (!onReview || busyKey) return;
    setBusyKey(`${c.elementId}-${c.seq}`);
    setError(null);
    try {
      await onReview(action, c);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusyKey(null);
    }
  };
  const thumb = LAYER_EDITOR.uiSplit.rowThumbPx;
  return (
    <div className="le-lp-pending" role="group" aria-label={g.groupLabel}>
      <div className="le-lp-pending-head">
        <button
          type="button"
          className="le-lp-pending-title"
          aria-expanded={expanded}
          title={expanded ? g.collapse : g.expand}
          onClick={() => setExpanded((v) => !v)}
          style={{ background: "none", border: "none", color: "inherit", cursor: "pointer", padding: 0, font: "inherit" }}
        >
          {expanded ? "▾" : "▸"} {fmt(g.title, { count: candidates.length })}
        </button>
        <button
          type="button"
          className="le-lp-pending-toggle"
          aria-pressed={visible}
          aria-label={visible ? g.visibleOnAria : g.visibleOffAria}
          title={visible ? g.visibleOnTip : g.visibleOffTip}
          onClick={onToggleVisible}
        >
          <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" aria-hidden="true">
            <path d="M2 12s3.5-7 10-7 10 7 10 7-3.5 7-10 7S2 12 2 12z" />
            {visible ? <circle cx="12" cy="12" r="3" /> : <path d="M4 4l16 16" />}
          </svg>
        </button>
      </div>
      {expanded && candidates.map((c) => (
        <div key={`${c.elementId}-${c.seq}`} className="le-lp-pending-row" data-candidate-id={c.elementId}>
          <img
            src={variantImageUrl(c.variantId, thumb)}
            alt=""
            draggable={false}
            className="le-lp-pending-thumb"
            style={{ width: thumb, height: thumb }}
          />
          <span className="le-lp-pending-name">
            {c.elementId} {c.name}
          </span>
          {onReview ? (
            <span className="le-lp-pending-actions">
              <button
                type="button"
                className="le-lp-pending-approve"
                disabled={busyKey !== null}
                title={g.approveTip}
                onClick={() => void review("approve", c)}
              >
                {g.approve}
              </button>
              {!c.taskId && (
                <button
                  type="button"
                  className="le-lp-pending-reject"
                  disabled={busyKey !== null}
                  title={g.rejectTip}
                  onClick={() => void review("reject", c)}
                >
                  {g.reject}
                </button>
              )}
            </span>
          ) : (
            <span className="le-lp-pending-tag">{g.tag}</span>
          )}
        </div>
      ))}
      {expanded && error && (
        <div className="le-lp-pending-error" role="alert">
          {error}
        </div>
      )}
    </div>
  );
}
