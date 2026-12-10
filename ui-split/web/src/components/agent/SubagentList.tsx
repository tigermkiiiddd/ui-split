import { memo } from "react";
import { AgentMarkdown } from "../AgentMarkdown";
import {
  subagentStatusLabel,
  contentKindTag,
  isContentKind,
  subagentKindIcon,
  type SubagentGroup,
} from "./subagentProgress";
import { subagentLiveTail, useSubagentStream } from "./subagentStream";
import { StreamText } from "./StreamText";
import { useMessages } from "../../i18n/useMessages";
import { fmt, plural } from "../../i18n/format";

/**
 * 子代理列表（常驻在对话左侧的窄列）：一位专家实例一行，点行把主区切到它的记录，
 * 再点当前行（或列表顶部的「主对话」）切回主 Agent 对话。无子代理时整列隐藏（父组件不渲染）。
 */
export const SubagentSidebar = memo(function SubagentSidebar({
  groups,
  activeId,
  onSelect,
}: {
  groups: SubagentGroup[];
  /** 主区正在看的专家实例；null = 主对话。 */
  activeId: string | null;
  onSelect: (agentId: string | null) => void;
}) {
  const m = useMessages();
  const sa = m.editors.agent.subagent;
  return (
    <div className="agent-subagent-col" role="list" aria-label={sa.listLabel}>
      <button
        type="button"
        role="listitem"
        className={`agent-subagent-row main ${activeId === null ? "active" : ""}`}
        aria-pressed={activeId === null}
        title={sa.mainTitle}
        onClick={() => onSelect(null)}
      >
        <span className="agent-subagent-row-main">
          <span className="agent-subagent-row-title">{sa.mainLabel}</span>
        </span>
      </button>
      {groups.map((group) => {
        const current = group.agentId === activeId;
        return (
          <button
            key={group.agentId}
            type="button"
            role="listitem"
            className={`agent-subagent-row ${current ? "active" : ""}`}
            aria-pressed={current}
            title={`${group.title || group.agentId}（${group.agentId}）`}
            onClick={() => onSelect(group.agentId)}
          >
            <span className="agent-subagent-row-main">
              <span className="agent-subagent-row-title">{group.title || group.agentId}</span>
              <span className="agent-subagent-row-meta">
                {fmt(sa.rowMeta, { segments: group.segments.length, items: group.itemCount })}
                {group.toolCount > 0 ? plural(group.toolCount, sa.toolSteps) : ""}
              </span>
              {/* 最新返回正文一行预览：列表上一眼看出这位专家说了什么 */}
              {group.lastReturn && (
                <span className="agent-subagent-row-preview">{group.lastReturn}</span>
              )}
            </span>
            <span className={`agent-subagent-badge ${group.status}`}>{subagentStatusLabel(group.status)}</span>
          </button>
        );
      })}
    </div>
  );
});

/**
 * 一位专家的完整记录（主区替换对话时渲染）：段落分隔行 + 逐条进度卡。
 * 卡片样式与主 Agent 同一套——说明文字走 thought 卡，工具步/段终等走 step 卡。
 * 滚动由外层 `.agent-log` 承担；切换专家时父层已吸底（进入即看最新）。
 */
export const SubagentTranscript = memo(function SubagentTranscriptImpl({
  group,
  live,
}: {
  group: SubagentGroup;
  /** 父会话是否在跑（进行中显示工作指示）。 */
  live: boolean;
}) {
  // token 级流式：本组正在流的那一步（已落盘的步不会出现在这里）。
  // 订阅点只有这个窄组件——高频 token 不唤醒面板其余部分。
  const stream = useSubagentStream();
  const tail = subagentLiveTail(stream, group);
  const m = useMessages();
  const sa = m.editors.agent.subagent;
  const st = m.editors.agent.stream;
  return (
    <div className="agent-transcript">
      <div className="agent-transcript-head">
        <span className="agent-subagent-row-title">{group.title || group.agentId}</span>
        <span className={`agent-subagent-badge ${group.status}`}>{subagentStatusLabel(group.status)}</span>
      </div>
      {group.segments.map((segment) => (
        <div className="agent-subagent-segment" key={segment.segment}>
          <div className="agent-subagent-segline">
            {fmt(sa.segmentLine, { n: segment.segment, status: subagentStatusLabel(segment.status) })}
          </div>
          {segment.items.map((item) => {
            // 对话内容（主 Agent 的指令 / 子代理的交付与上报）渲染成气泡：
            // 入站靠右（同主对话的用户气泡），出站靠左（同主对话的 bot 气泡），正文走 Markdown。
            if (isContentKind(item.kind)) {
              const inbound = item.kind === "in";
              return (
                <div className={`agent-subagent-exchange ${inbound ? "in" : "out"}`} key={item.id}>
                  <span className={`agent-subagent-exchange-tag ${item.kind}`}>{contentKindTag(item.kind)}</span>
                  <div className={`agent-msg ${inbound ? "user" : "bot"}`}>
                    <AgentMarkdown text={item.text} />
                  </div>
                </div>
              );
            }
            return item.kind === "narration" ? (
              <div className="agent-msg thought" key={item.id}>
                {subagentKindIcon(item.kind)} {item.text}
              </div>
            ) : (
              <div className="agent-msg step" key={item.id}>
                {subagentKindIcon(item.kind)} {item.text}
              </div>
            );
          })}
        </div>
      ))}
      {tail && (
        <div className="agent-msg thought agent-streaming">
          {tail.notice && (
            <div className="agent-stream-notice" title={st.noticeTitle}>
              ⚠ {tail.notice}
            </div>
          )}
          {tail.thinking && <div className="agent-thinking"><pre><StreamText text={tail.thinking} /></pre></div>}
          {tail.text && <StreamText text={tail.text} className="agent-stream-text" />}
          <span className="agent-cursor">▊</span>
        </div>
      )}
      {live && group.status === "running" && !tail && (
        <div className="agent-msg step agent-subagent-live-hint">{st.working}</div>
      )}
    </div>
  );
});
