import { useCallback, useState } from "react";
import type { PanelFilter } from "./uiSplitViewModel";
import type { ExtractDraft, ExtractDrafts } from "./extractDrafts";

/**
 * 拆 UI 面板的纯界面状态（筛选、展开哪一行、选哪次尝试、操作记录是否展开）。
 * 不持有任何作业权威态：数据全部来自后端，这里只记「用户此刻看哪里」。
 */
export function useUiSplitPanelView(): {
  filter: PanelFilter;
  setFilter: (next: PanelFilter) => void;
  filterOpen: boolean;
  toggleFilterOpen: () => void;
  logOpen: boolean;
  toggleLog: () => void;
  expandedId: string | null;
  toggleExpanded: (elementId: string) => void;
  attemptPick: number | null;
  pickAttempt: (index: number) => void;
  /** 抠图表单里用户改过的提示词草稿（按元素 id；单个提交与批量提交共用）。 */
  drafts: ExtractDrafts;
  setDraft: (elementId: string, draft: ExtractDraft) => void;
} {
  const [filter, setFilterState] = useState<PanelFilter>("all");
  const [filterOpen, setFilterOpen] = useState(false);
  const [logOpen, setLogOpen] = useState(false);
  const [expandedId, setExpandedId] = useState<string | null>(null);
  const [attemptPick, setAttemptPick] = useState<number | null>(null);

  const toggleExpanded = useCallback((elementId: string) => {
    setExpandedId((cur) => (cur === elementId ? null : elementId));
    // 换行时尝试选择回到「最近一次」
    setAttemptPick(null);
  }, []);

  const [drafts, setDrafts] = useState<ExtractDrafts>({});
  const setDraft = useCallback(
    (elementId: string, draft: ExtractDraft) => setDrafts((cur) => ({ ...cur, [elementId]: draft })),
    []
  );

  const pickAttempt = useCallback((index: number) => setAttemptPick(index), []);
  const setFilter = useCallback((next: PanelFilter) => setFilterState(next), []);
  const toggleFilterOpen = useCallback(() => setFilterOpen((v) => !v), []);
  const toggleLog = useCallback(() => setLogOpen((v) => !v), []);

  return {
    filter,
    setFilter,
    filterOpen,
    toggleFilterOpen,
    logOpen,
    toggleLog,
    expandedId,
    toggleExpanded,
    attemptPick,
    pickAttempt,
    drafts,
    setDraft,
  };
}
