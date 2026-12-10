import { useState } from "react";
import type { UiSplitBatchItem, UiSplitBatchResultRow } from "../../useUiSplitJob";
import { fmt } from "../../../../i18n/format";
import { useMessages } from "../../../../i18n/useMessages";
import { batchSummary } from "./extractDrafts";

/**
 * 列表上方的「批量抠图」条：把所有「待做 + 已写好抠图提示词」的元素一次提交。
 * 要提交哪些由 batchItemsOf 挑（只看有没有提示词等「是否有意提交」）；上层挡着、框重叠、图片字逐字等规则全在后端，
 * 逐元素判定，没提交的在下面逐条列出后端原因，不静默跳过。
 */
export function UiSplitBatchBar({
  items,
  nameOf,
  onSubmit,
}: {
  items: UiSplitBatchItem[];
  nameOf: (elementId: string) => string;
  onSubmit: (items: UiSplitBatchItem[]) => Promise<UiSplitBatchResultRow[]>;
}) {
  const m = useMessages();
  const b = m.layerEditorPanels.uiSplit.batchBar;
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<{ text: string; bad: boolean } | null>(null);

  const submit = async () => {
    if (busy || items.length === 0) return;
    setBusy(true);
    setMessage(null);
    try {
      const rows = await onSubmit(items);
      setMessage({ text: batchSummary(rows, nameOf), bad: rows.some((r) => !r.ok) });
    } catch (err) {
      setMessage({ text: err instanceof Error ? err.message : String(err), bad: true });
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="ui-split-batch">
      <button
        type="button"
        className="ui-split-extract-go"
        disabled={busy || items.length === 0}
        title={
          items.length === 0 ? b.emptyTip : b.runTip
        }
        onClick={() => void submit()}
      >
        {busy ? b.submitting : fmt(b.batch, { count: items.length })}
      </button>
      {message && (
        <div className={message.bad ? "ui-split-extract-error" : "ui-split-batch-ok"} role="status" style={{ whiteSpace: "pre-wrap" }}>
          {message.text}
        </div>
      )}
    </div>
  );
}
