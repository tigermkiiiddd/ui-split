import type { UiSplitAttemptView, UiSplitJobView } from "../../useUiSplitJob";

/** 待审候选：一个元素的「待判断」尝试（抠图产物 + 候选落点），或作业级修补尝试（jobAttempts）。只读，不进草稿、不能选中编辑。 */
export interface PendingCandidate {
  elementId: string;
  name: string;
  seq: number;
  variantId: string;
  placeRect: { x: number; y: number; w: number; h: number };
  /** 非空 = 作业级修补尝试（jobAttempts），采纳走 POST /api/ui-split/applyTask（无驳回）。 */
  taskId?: string;
}

/**
 * 待审候选（纯函数，界面派生，不落后端、不存状态）。
 * 1) 元素级：只取后端派生状态为「待判断」的尝试，且已有抠图产物与候选落点；
 * 2) 作业级（jobAttempts）：只取未采纳（!adopted）且任务已完成的修补尝试（lastTask.status === "done"）。
 * 采用/采纳后状态推进，自然从列表里消失；作业不在面板（丢弃/无作业）时整个列表为空。
 */
export function pendingCandidatesOf(job: UiSplitJobView | null): PendingCandidate[] {
  if (!job) return [];
  const out: PendingCandidate[] = [];
  for (const e of job.elements) {
    const hit = e.attempts.find(isPendingAttempt);
    if (!hit || !hit.variantId || !hit.placeRect) continue;
    out.push({
      elementId: e.id,
      name: e.name,
      seq: hit.seq,
      variantId: hit.variantId,
      placeRect: hit.placeRect,
    });
  }
  for (const a of job.jobAttempts ?? []) {
    const resultVar = a.lastTask?.resultVariantIds?.[0];
    if (a.adopted || a.lastTask?.status !== "done" || !a.taskId || !resultVar) continue;
    out.push({
      elementId: a.taskId,
      name: a.note || a.op,
      seq: a.seq,
      variantId: resultVar,
      placeRect: a.rect ?? { x: 0, y: 0, w: job.source.width, h: job.source.height },
      taskId: a.taskId,
    });
  }
  return out;
}

/** 尝试是否为「待判断」（后端状态字面量，与 AttemptStateOf 同口径）。 */
export function isPendingAttempt(a: UiSplitAttemptView): boolean {
  // i18n-exempt: 后端派生状态字面量，必须与 AttemptStateOf 一字不差（逻辑比较，不是界面文字）
  return a.state === "待判断";
}
