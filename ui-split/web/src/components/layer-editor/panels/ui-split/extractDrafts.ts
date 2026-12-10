import type {
  UiSplitAttemptView,
  UiSplitBatchItem,
  UiSplitBatchResultRow,
  UiSplitElementView,
} from "../../useUiSplitJob";
import { fmt } from "../../../../i18n/format";
import { msg } from "../../../../i18n/messages";
import { elementVisual, latestAttempt } from "./uiSplitViewModel";

/** 用户在抠图表单里写的提示词草稿（纯界面输入态，不是权威数据；提交后以后端记录为准）。 */
export interface ExtractDraft {
  cutout: string;
  remove: string;
}

export type ExtractDrafts = Readonly<Record<string, ExtractDraft>>;

/**
 * 某元素表单里此刻显示/提交的提示词：用户改过 = 草稿；没改过 = 取给定那次尝试记录的提示词（没有尝试 = 空，不替用户编）。
 */
export function draftOf(e: UiSplitElementView, drafts: ExtractDrafts, attempt: UiSplitAttemptView | null): ExtractDraft {
  return drafts[e.id] ?? { cutout: attempt?.cutoutPrompt ?? "", remove: attempt?.removePrompt ?? "" };
}

/**
 * 「批量抠图」要提交的元素：待做 + 能抠（后端 extractable）+ 不在抠 + 没有等你审批的结果 + 抠图提示词非空。
 * 提示词取草稿，没改过取最近一次尝试记录的。这里只挑「有意提交」的，规则（上层挡着、框重叠、图片字逐字…）全由后端逐个元素判定。
 */
export function batchItemsOf(elements: readonly UiSplitElementView[], drafts: ExtractDrafts): UiSplitBatchItem[] {
  const items: UiSplitBatchItem[] = [];
  for (const e of elements) {
    if (e.state !== "todo" || !e.extractable || e.liveState === "running") continue;
    if (elementVisual(e) === "wait") continue;
    const d = draftOf(e, drafts, latestAttempt(e.attempts));
    if (d.cutout.trim() === "") continue;
    items.push({ elementId: e.id, prompt: d.cutout, removePrompt: d.remove });
  }
  return items;
}

/** 批量结果的一句话汇总：已提交几个 + 没提交的各自原因（后端原话）。 */
export function batchSummary(rows: readonly UiSplitBatchResultRow[], nameOf: (id: string) => string): string {
  const t = msg().layerEditorPanels.uiSplit.extractDrafts;
  const ok = rows.filter((r) => r.ok).length;
  const bad = rows.filter((r) => !r.ok);
  if (bad.length === 0) return fmt(t.submitted, { ok });
  const lines = bad.map((r) => fmt(t.skippedLine, { name: nameOf(r.elementId), reason: r.error ?? t.unknownReason })).join("\n");
  return fmt(t.partial, { ok, skipped: bad.length, lines });
}
