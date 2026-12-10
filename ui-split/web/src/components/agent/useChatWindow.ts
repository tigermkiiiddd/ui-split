import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type RefObject } from "react";
import type { AgentChatMessage } from "../../api";

/** 首屏与每次向上加载的条数。 */
export const CHAT_WINDOW_PAGE = 60;
/** 滚动到离顶不足此距离（px）就提前加载更早一页，往上读时不会撞到"墙"。 */
const LOAD_EARLIER_THRESHOLD = 300;

/**
 * 聊天流的「历史窗口」：只渲染尾部一页，滚到顶部附近再向上多显示一页——
 * 与贴底跟随对称（底部按需吸附，顶部按需展开）。
 *
 * 窗口起点按**消息 id** 钉住，而不是"距末尾 N 条"：后者会随新消息追加整体后移，
 * 窗口顶部的卡被挤出 DOM，正在阅读的人画面会被推着走。钉 id 后新消息只在底部增长。
 * id 找不到（换会话 / rerun 截断）自动回落到"末尾一页"并重新钉住。
 *
 * 向上展开时先记下 scrollHeight/scrollTop，DOM 提交后按高度差补回 scrollTop，
 * 视口里正在看的那几张卡纹丝不动（配合容器 `overflow-anchor: none`，只有这一处写滚动量）。
 */
export function useChatWindow(messages: AgentChatMessage[], scrollRef: RefObject<HTMLElement | null>) {
  const [startId, setStartId] = useState<string | null>(null);
  const restoreRef = useRef<{ height: number; top: number } | null>(null);

  const pinnedIndex = useMemo(
    () => (startId ? messages.findIndex((m) => m.id === startId) : -1),
    [messages, startId]
  );
  const start = pinnedIndex >= 0 ? pinnedIndex : Math.max(0, messages.length - CHAT_WINDOW_PAGE);

  // 未钉住（首次打开 / 换会话 / 起点被截断）：钉在当前窗口首条
  useEffect(() => {
    if (pinnedIndex >= 0 || messages.length === 0) return;
    setStartId(messages[start].id);
  }, [pinnedIndex, messages, start]);

  const loadEarlier = useCallback(() => {
    const el = scrollRef.current;
    if (!el || start <= 0 || restoreRef.current) return;
    restoreRef.current = { height: el.scrollHeight, top: el.scrollTop };
    setStartId(messages[Math.max(0, start - CHAT_WINDOW_PAGE)].id);
  }, [messages, scrollRef, start]);

  useLayoutEffect(() => {
    const pending = restoreRef.current;
    const el = scrollRef.current;
    if (!pending || !el) return;
    restoreRef.current = null;
    el.scrollTop = pending.top + (el.scrollHeight - pending.height);
  }, [startId, scrollRef]);

  const onScroll = useCallback(
    (e: { currentTarget: HTMLElement }) => {
      if (e.currentTarget.scrollTop <= LOAD_EARLIER_THRESHOLD) loadEarlier();
    },
    [loadEarlier]
  );

  const shown = useMemo(() => (start > 0 ? messages.slice(start) : messages), [messages, start]);
  return { shown, hiddenCount: start, loadEarlier, onScroll };
}
