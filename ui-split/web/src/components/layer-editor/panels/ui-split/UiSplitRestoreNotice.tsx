import { useState } from "react";
import { fmt } from "../../../../i18n/format";
import { useMessages } from "../../../../i18n/useMessages";

/**
 * 工作底图被自动从后台备份放回的通知（后端 status.workingBaseRestoredAt）。
 * 关掉后按放回时刻记在组件内；之后又发生一次新的放回（时刻变了）才会再显示。
 */
export function UiSplitRestoreNotice({ restoredAt }: { restoredAt: string | null }) {
  const m = useMessages();
  const r = m.layerEditorPanels.uiSplit.restore;
  const [dismissedAt, setDismissedAt] = useState<string | null>(null);
  if (!restoredAt || restoredAt === dismissedAt) return null;
  return (
    <div className="ui-split-notice" role="status">
      <span>{fmt(r.restored, { time: new Date(restoredAt).toLocaleTimeString() })}</span>
      <button type="button" className="ui-split-notice-close" onClick={() => setDismissedAt(restoredAt)}>
        {r.dismiss}
      </button>
    </div>
  );
}
