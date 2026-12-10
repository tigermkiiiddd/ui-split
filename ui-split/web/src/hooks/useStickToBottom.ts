import { useCallback, useEffect, useRef } from "react";

/**
 * 距底容差（px）：只吸收亚像素取整与滚动条取整，不做宽容量吸附——
 * 「在最底下」就是滚动条真的拉到了最下面，离底一点就交还阅读位置。
 */
export const CHAT_BOTTOM_EPS = 4;

/** 吸底判定：滚动量距底部不超过容差即视为「用户在最底部」。 */
export function isAtBottom(m: { scrollTop: number; scrollHeight: number; clientHeight: number }): boolean {
  return m.scrollHeight - m.scrollTop - m.clientHeight <= CHAT_BOTTOM_EPS;
}

/**
 * 尾部观察窗口：只盯最后 K 张卡。新卡追加、流式卡增高、末卡图片落位都发生在尾部，
 * 观察它们就够；**不再遍历全部子节点**——那在千条会话里每次追加都要扫一遍
 * （累计 O(n²)），是"会话越长越卡"的直接来源之一。
 *
 * 代价：更早的历史卡（离底超过 K 张）若自身长高（例如里面的图加载完），
 * 不再触发重新吸底。影响仅限于"那一刻离底少几像素"，下一次高度变化即补上；
 * 换取的是每帧成本与历史长度无关。
 */
const TAIL_OBSERVE_COUNT = 5;

/**
 * 聊天流吸底跟随：只有滚动条真的在最底部时才跟随新内容（流式 token 增长、落盘卡追加、
 * 图片落位、输入区/提问面板改高），其余任何位置都不写 scrollTop——阅读位置不被
 * 下方冒出的东西推走。上滚即脱钩，拉回最底即自动恢复跟随。
 *
 * 跟随由 ResizeObserver 驱动（滚动区自身 + 尾部 K 张卡），每帧先于绘制生效一次，不闪跳；
 * 容器关掉浏览器滚动锚定（`overflow-anchor: none`），滚动量只由本 hook 与历史窗口展开写。
 *
 * 订阅的断开/重建（切页签卸载重挂）不丢状态：贴底者回来仍在最新一条，
 * 阅读者回来还在原处。
 *
 * @param resetKey 滚动区被卸载重挂（切页签）时换键重订阅。
 */
export function useStickToBottom<T extends HTMLElement>(resetKey?: unknown) {
  const ref = useRef<T>(null);
  const stuckRef = useRef(true);
  const stashRef = useRef(0);

  /** 贴底跟随：不在底部时直接返回，不读也不写滚动量。 */
  const follow = useCallback(() => {
    const el = ref.current;
    if (!el || !stuckRef.current) return;
    el.scrollTop = el.scrollHeight;
  }, []);

  /** 主动吸附（提交消息 / 回答提问 / 切会话）：钉回底部并恢复跟随。 */
  const stick = useCallback(() => {
    stuckRef.current = true;
    follow();
  }, [follow]);

  useEffect(() => {
    const el = ref.current;
    if (!el) return;
    let lastTop = el.scrollTop;
    // 脱钩只认「用户主动往上」：scrollTop 变小、或滚轮向上。
    // 内容增高（流式 token / 图片落位）发生在 ResizeObserver 回调之前的空隙里，
    // 此时任何一次 scroll 事件若按「离底距离」重新判定，会把还贴着底的人误判成阅读者
    // → 吸底莫名失效；所以「离底」只用来重新吸附，不用来脱钩。
    const measure = () => {
      const top = el.scrollTop;
      if (isAtBottom(el)) stuckRef.current = true;
      else if (top < lastTop) stuckRef.current = false;
      lastTop = top;
      if (!stuckRef.current) stashRef.current = top;
    };
    // 滚轮向上先于 scroll 事件脱钩：否则流式增长的一帧 follow 会把用户刚上滚的位置拽回底部
    const onWheel = (e: WheelEvent) => {
      if (e.deltaY < 0 && el.scrollTop > 0) stuckRef.current = false;
    };
    el.addEventListener("scroll", measure, { passive: true });
    el.addEventListener("wheel", onWheel, { passive: true });
    // 重挂回来：贴底者交给观察器跟到底；阅读者回到原滚动位置
    if (stuckRef.current) follow();
    else el.scrollTop = Math.max(0, Math.min(stashRef.current, el.scrollHeight - el.clientHeight));
    lastTop = el.scrollTop;

    // 滚动区自身变化吃视口（输入区/提问面板改高、拖宽面板），尾部卡片变化吃行高。
    const ro = new ResizeObserver(follow);
    const observed = new Set<Element>();
    const syncTargets = () => {
      // 只取尾部 K 张（O(K)，与消息总数无关）；容器自身恒观察。
      const kids = el.children;
      const want = new Set<Element>([el]);
      for (let i = Math.max(0, kids.length - TAIL_OBSERVE_COUNT); i < kids.length; i += 1) want.add(kids[i]);
      for (const child of [...observed]) {
        if (want.has(child)) continue;
        ro.unobserve(child);
        observed.delete(child);
      }
      for (const child of want) {
        if (observed.has(child)) continue;
        observed.add(child);
        ro.observe(child); // 首次观察即回调一次，新卡落位跟到位
      }
    };
    ro.observe(el);
    syncTargets();
    const mo = new MutationObserver(syncTargets);
    mo.observe(el, { childList: true });

    return () => {
      el.removeEventListener("scroll", measure);
      el.removeEventListener("wheel", onWheel);
      ro.disconnect();
      mo.disconnect();
    };
  }, [follow, resetKey]);

  return { ref, stick };
}
