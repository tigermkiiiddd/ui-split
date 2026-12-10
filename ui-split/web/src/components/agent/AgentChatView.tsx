import { useEffect, useMemo, useRef, useState } from "react";
import { useStickToBottom } from "../../hooks/useStickToBottom";
import { splitModelValue } from "../../graph/modelOptions";
import type { AgentReasoningEffort } from "../../session";
import { AgentAskPanel, activeAgentAskMessageId } from "./AgentAskPanel";
import { AgentComposer, type AgentComposerHandle } from "./AgentComposer";
import { AgentLiveStream } from "./AgentLiveStream";
import { AgentMessageCard } from "./AgentMessageCard";
import { useChatWindow } from "./useChatWindow";
import { lastThinkingMessageId } from "./agentThinking";
import { collectSubagents } from "./subagentProgress";
import { SubagentSidebar, SubagentTranscript } from "./SubagentList";
import { usageCellsOf } from "./agentUsage";
import { useAgentConversation } from "./AgentConversationContext";
import { useMessages } from "../../i18n/useMessages";
import { fmt, plural } from "../../i18n/format";

/** 会话列表时间显示：今天只给时分，更早给 月/日 时分。 */
function fmtSessionTime(unixSec: number): string {
  const d = new Date(unixSec * 1000);
  const now = new Date();
  const hh = String(d.getHours()).padStart(2, "0");
  const mm = String(d.getMinutes()).padStart(2, "0");
  return d.toDateString() === now.toDateString()
    ? `${hh}:${mm}`
    : `${d.getMonth() + 1}/${d.getDate()} ${hh}:${mm}`;
}

/**
 * Agent 对话视图：会话条 + 对话流（含子代理列表）+ 提问面板/输入框。
 * 状态全部来自 AgentConversationProvider（唯一状态源），这里只持有纯视图态：
 * 会话菜单展开、思考显隐、正在看哪个子代理、本视图收起的提问、输入框草稿。
 * 面板坞挂的就是这个组件，读 Provider 里的一份会话——不同视图各自的草稿互不干扰。
 * （老仓库的聊天附图/@节点引用随画布与参考图库不移植，见 AgentConversationContext 注。）
 */
export function AgentChatView() {
  const m = useMessages();
  const ch = m.editors.agent.chat;
  const sess = m.editors.agent.sessions;
  const th = m.editors.agent.thinking;
  const conv = useAgentConversation();
  const { sessions, sessionId, messages, mainMessages, busy, runningSessionIds, compactionView } = conv;

  // 输入框正文状态在 AgentComposer 内部自持（打字不牵动消息列表重渲染）；
  // reedit 需要从外部重填草稿，经 handle 打通。
  const composerRef = useRef<AgentComposerHandle>(null);
  // 会话列表面板：展开态 + 行内待确认删除的会话 id（点 🗑 先出「删？/否」，防误触）
  const [sessionMenuOpen, setSessionMenuOpen] = useState(false);
  const [confirmDeleteId, setConfirmDeleteId] = useState<string | null>(null);
  const [showThinking, setShowThinking] = useState(true);

  // 以下三项都是整数组扫描：放进 useMemo 后只在 messages 真变时算一次。
  const hasThinking = useMemo(
    () => mainMessages.some((m) => (m.role === "assistant" || m.role === "thought") && !!m.thinking),
    [mainMessages]
  );
  // 只有最新一条思考默认展开；更早的在挂载（=重新打开会话）时收起。
  // 已挂载的卡不因新消息到来而收起——卡片内部 state 首值只在挂载时取一次。
  const lastThinkingId = useMemo(() => lastThinkingMessageId(mainMessages), [mainMessages]);
  const activeAskMessageId = useMemo(() => activeAgentAskMessageId(mainMessages), [mainMessages]);
  const activeAskMessage = useMemo(
    () => (activeAskMessageId ? mainMessages.find((message) => message.id === activeAskMessageId) ?? null : null),
    [activeAskMessageId, mainMessages]
  );
  // 跳过=不回答：本地收起提问面板，不给 Agent 发任何消息（仅本视图记忆，刷新后问题仍在）。
  const [dismissedAskIds, setDismissedAskIds] = useState<Set<string>>(() => new Set());
  const askPanelVisible = activeAskMessage?.ask != null && !dismissedAskIds.has(activeAskMessage.id);
  // 聊天流吸底：只在滚动条位于最底部时跟随新内容，其余时候一律不动阅读位置。
  const { ref: chatLogRef, stick: chatStick } = useStickToBottom<HTMLDivElement>("agent");
  // 历史窗口：只渲染尾部一页，滚到顶部附近再向上展开（与吸底对称）。
  const { shown, hiddenCount, loadEarlier, onScroll: onChatScroll } = useChatWindow(mainMessages, chatLogRef);
  // 子代理列表（侧栏常驻，无子代理整列隐藏）：按实例聚组、最近干活的排最上。
  // viewAgentId = 主区正在看哪一位专家（null=主对话）；切会话/换界面回到主对话。
  const subagents = useMemo(() => collectSubagents(messages), [messages]);
  const [viewAgentId, setViewAgentId] = useState<string | null>(null);
  const activeSubagent = useMemo(
    () => (viewAgentId ? subagents.find((g) => g.agentId === viewAgentId) ?? null : null),
    [viewAgentId, subagents]
  );
  useEffect(() => {
    setViewAgentId(null);
  }, [sessionId]);

  // 切会话/切子代理视图停在最新一条（要看最新，随后自己上滚即解除吸附）
  useEffect(() => {
    if (sessionId) chatStick();
  }, [sessionId, viewAgentId, chatStick]);

  const sendLine = (line: string) => {
    chatStick();
    void conv.send(line);
  };

  const reeditMessage = async (messageId: string, text: string) => {
    if (await conv.truncateForReedit(messageId)) composerRef.current?.setDraft(text);
  };

  // 消息卡文案里的两个回调经 ref 传给 memo 卡：函数 identity 每轮渲染都会变，
  // 直接当 props 传会让 AgentMessageCard 的 memo 全部失效（等于没拆）。
  // 卡内只把回调原样绑到按钮上，不在渲染期读，故渲染时恒取最新实现即可。
  const rerunRef = useRef<(messageId: string, text: string) => void>(() => {});
  rerunRef.current = (messageId, text) => void conv.rerun(messageId, text);
  const reeditRef = useRef<(messageId: string, text: string) => void>(() => {});
  reeditRef.current = (messageId, text) => void reeditMessage(messageId, text);

  return (
    <>
      <div className="agent-session-bar">
        <button
          type="button"
          className={`agent-session-toggle ${sessionMenuOpen ? "open" : ""}`}
          disabled={busy}
          title={sess.menuTitle}
          onClick={() => {
            setConfirmDeleteId(null);
            setSessionMenuOpen((v) => !v);
          }}
        >
          <span className="agent-session-current">
            {sessions.find((s) => s.sessionId === sessionId)?.title ?? sessionId ?? sess.noSession}
          </span>
          <span className="agent-session-chevron">▾</span>
        </button>
        <button
          type="button"
          onClick={() => void conv.newSession().then((ok) => ok && setSessionMenuOpen(false))}
          disabled={busy}
          title={sess.newTitle}
        >
          ＋
        </button>
        <button
          type="button"
          className="agent-compact-button"
          onClick={() => void conv.compact()}
          disabled={!sessionId || !compactionView.canCompact}
          title={compactionView.reason ?? ch.compact}
        >
          {compactionView.state === "queued" ? ch.queued : compactionView.state === "running" ? ch.compacting : ch.compact}
        </button>
        {conv.compactionNotice && (
          <span className="agent-compact-notice" role="status">
            {conv.compactionNotice}
          </span>
        )}

        {sessionMenuOpen && (
          <>
            <div
              className="agent-session-backdrop"
              onClick={() => {
                setSessionMenuOpen(false);
                setConfirmDeleteId(null);
              }}
            />
            <div className="agent-session-menu">
              {sessions.length === 0 ? (
                <div className="agent-session-empty">{sess.noSession}</div>
              ) : (
                [...sessions]
                  .sort((a, b) => b.updatedAt - a.updatedAt)
                  .map((s) => {
                    const running = runningSessionIds.includes(s.sessionId);
                    return (
                      <div key={s.sessionId} className={`agent-session-row ${s.sessionId === sessionId ? "active" : ""}`}>
                        <button
                          type="button"
                          className="agent-session-pick"
                          disabled={busy}
                          title={s.title || s.sessionId}
                          onClick={() => void conv.pickSession(s.sessionId).then((ok) => ok && setSessionMenuOpen(false))}
                        >
                          <span className="agent-session-title">{s.title || s.sessionId}</span>
                          <span className="agent-session-meta">
                            {running ? sess.running : fmt(sess.meta, { count: s.messageCount, time: fmtSessionTime(s.updatedAt) })}
                          </span>
                        </button>
                        {confirmDeleteId === s.sessionId ? (
                          <span className="agent-session-confirm-inline">
                            {sess.confirmDelete}
                            <button
                              type="button"
                              className="danger"
                              onClick={() => void conv.deleteSession(s.sessionId).then((ok) => ok && setConfirmDeleteId(null))}
                            >
                              {sess.delete}
                            </button>
                            <button type="button" onClick={() => setConfirmDeleteId(null)}>
                              {sess.no}
                            </button>
                          </span>
                        ) : (
                          <button
                            type="button"
                            className="agent-session-del"
                            disabled={running}
                            title={running ? sess.deleteRunning : sess.deleteTitle}
                            onClick={() => setConfirmDeleteId(s.sessionId)}
                          >
                            🗑
                          </button>
                        )}
                      </div>
                    );
                  })
              )}
            </div>
          </>
        )}
      </div>
      <div className="agent-body">
        {/* 子代理列表：常驻在对话左侧，无子代理时整列隐藏；点击切换主区视图。
            activeId 用解析后的视图（选中的实例若已不在列表里＝主区已回落到主对话）。 */}
        {subagents.length > 0 && (
          <SubagentSidebar groups={subagents} activeId={activeSubagent?.agentId ?? null} onSelect={setViewAgentId} />
        )}
        <div className="agent-log agent-chat-log" ref={chatLogRef} onScroll={activeSubagent ? undefined : onChatScroll}>
          {activeSubagent ? (
            <SubagentTranscript group={activeSubagent} live={busy} />
          ) : mainMessages.length === 0 && !busy ? (
            <div className="agent-msg sys">{ch.empty}</div>
          ) : (
            <>
              {hiddenCount > 0 && (
                <button type="button" className="agent-load-earlier" onClick={loadEarlier}>
                  {plural(hiddenCount, ch.loadEarlier)}
                </button>
              )}
              {/* 每条卡是 memo 组件：未变的消息在上千条会话里也不参与重算。
                  key 用消息 id（稳定），回调用 ref 稳定化，props 才能真命中 memo。 */}
              {shown.map((m) => (
                <AgentMessageCard
                  key={m.id}
                  message={m}
                  isPendingAsk={m.id === activeAskMessageId}
                  showThinking={showThinking}
                  defaultThinkingOpen={m.id === lastThinkingId}
                  busy={busy}
                  ctxMax={conv.ctxMax}
                  onRerun={rerunRef.current}
                  onReedit={reeditRef.current}
                />
              ))}
              <AgentLiveStream sessionId={sessionId} messages={mainMessages} showThinking={showThinking} />
            </>
          )}
        </div>
      </div>
      {askPanelVisible ? (
        <AgentAskPanel
          key={activeAskMessage.id}
          ask={activeAskMessage.ask!}
          disabled={busy}
          onSubmit={(answer) => sendLine(answer)}
          onSkip={() => setDismissedAskIds((current) => new Set(current).add(activeAskMessage.id))}
        />
      ) : (
        <div className="agent-composer">
          {/* 发送失败：输入框上方直接说清原因（不靠写会话记录）。 */}
          {conv.sendError && (
            <div className="agent-send-error" role="alert">
              {fmt(ch.sendFailed, { reason: conv.sendError })}
            </div>
          )}
          <AgentComposer
            busy={busy}
            disabled={busy}
            handleRef={composerRef}
            onSubmit={sendLine}
            onCancelRun={() => void conv.cancelRun()}
          />
          <div className="agent-composer-tools">
            <label
              className="agent-reasoning"
              title={ch.modelTitle}
            >
              <span>{ch.modelLabel}</span>
              <select
                className="agent-reasoning-select agent-model-select"
                value={conv.modelValue}
                disabled={busy}
                onChange={(e) => conv.setModelValue(e.target.value)}
              >
                <option value="">{ch.modelDefault}</option>
                {conv.modelValue && !conv.textModels.some((o) => o.value === conv.modelValue) && (
                  <option value={conv.modelValue}>{fmt(ch.modelInvalid, { modelId: splitModelValue(conv.modelValue).modelId })}</option>
                )}
                {conv.textModels.map((o) => (
                  <option key={o.value} value={o.value}>
                    {o.provider.displayName || o.provider.providerId} / {o.model.displayName || o.model.id}
                  </option>
                ))}
              </select>
            </label>
            <label
              className="agent-reasoning"
              title={
                conv.declaredEfforts.length > 0
                  ? fmt(ch.effortTitle, { efforts: conv.declaredEfforts.join(" / ") })
                  : ch.effortTitleDefault
              }
            >
              <span>{ch.effortLabel}</span>
              <select
                className="agent-reasoning-select"
                value={conv.reasoningEffort}
                disabled={busy}
                onChange={(e) => conv.setReasoningEffort(e.target.value as AgentReasoningEffort)}
              >
                {conv.effortChoices.map((v) => (
                  <option key={v} value={v}>
                    {v}
                  </option>
                ))}
              </select>
            </label>
            {conv.lastUsage && (
              <span
                className="agent-usage"
                title={ch.usageTitle}
              >
                {usageCellsOf(conv.lastUsage).join(" · ")}
              </span>
            )}
            {hasThinking && (
              <button
                type="button"
                className={`agent-thinking-toggle ${showThinking ? "active" : ""}`}
                onClick={() => setShowThinking((v) => !v)}
                title={th.toggleAll}
              >
                {showThinking ? th.hide : th.show}
              </button>
            )}
          </div>
        </div>
      )}
    </>
  );
}
