import { useMemo } from "react";
import type { AgentChatMessage } from "../../api";
import { useAgentRunState } from "../../hooks/useAgentRuns";
import { StreamText } from "./StreamText";
import { useMessages } from "../../i18n/useMessages";

/**
 * 当前会话唯一的 token 级订阅点。流式更新只重渲染这几张临时卡，
 * 不再唤醒 AgentPanel、历史消息和输入框。
 *
 * 落盘交棒：`persistedSteps` 收集当前 run 已落盘的步号，流式卡命中即不再渲染，
 * 由落盘卡接替——按 runId+步号精确换手，不靠文本比对。
 */
export function AgentLiveStream({
  sessionId,
  messages,
  showThinking,
}: {
  sessionId: string | null;
  messages: AgentChatMessage[];
  showThinking: boolean;
}) {
  const m = useMessages();
  const currentRun = useAgentRunState(sessionId);
  const streamSteps = currentRun?.streamSteps ?? {};
  const curRunId = currentRun?.runId ?? null;
  const persistedSteps = useMemo(() => {
    const result = new Set<number>();
    for (const message of messages) {
      if (
        (message.role === "thought" || message.role === "assistant") &&
        message.stepIndex != null &&
        (!message.runId || !curRunId || message.runId === curRunId)
      ) {
        result.add(message.stepIndex);
      }
    }
    return result;
  }, [curRunId, messages]);
  const liveStreamSteps = Object.entries(streamSteps)
    .map(([k, v]) => ({ step: Number(k), text: v.text, thinking: v.thinking, notice: v.notice }))
    .filter((s) => (s.text || s.thinking) && !persistedSteps.has(s.step))
    .sort((a, b) => a.step - b.step);

  return (
    <>
      {liveStreamSteps.map((s) => (
        <div className="agent-msg thought agent-streaming" key={`stream-${s.step}`}>
          {s.notice && (
            <div className="agent-stream-notice" title={m.editors.agent.stream.noticeTitle}>
              ⚠ {s.notice}
            </div>
          )}
          {s.thinking && showThinking && (
            <div className="agent-thinking">
              <div className="agent-thinking-label">{m.editors.agent.thinking.label}</div>
              <pre>
                <StreamText text={s.thinking} />
              </pre>
            </div>
          )}
          {/* 流式阶段只更新尾块文本节点（已流出的部分封块不动）；终稿落盘后再一次性解析 Markdown。 */}
          {s.text && <StreamText text={s.text} className="agent-stream-text" />}
          <span className="agent-cursor">▊</span>
        </div>
      ))}
    </>
  );
}
