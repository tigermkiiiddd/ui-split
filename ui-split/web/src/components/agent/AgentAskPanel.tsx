import { useState } from "react";
import type { AgentAskPrompt, AgentChatMessage } from "../../api";
import { useMessages } from "../../i18n/useMessages";
import { fmt } from "../../i18n/format";

/**
 * 只有会话里最后一次 ask_user 且其后没有 user 回复时仍待回答。
 * 已回答的批次保留在历史数据中，但不再占用提问界面。
 */
export function activeAgentAskMessageId(messages: AgentChatMessage[]): string | null {
  let lastUser = -1;
  let lastAsk = -1;
  for (let i = 0; i < messages.length; i += 1) {
    if (messages[i]!.role === "user") lastUser = i;
    if (messages[i]!.role === "assistant" && (messages[i]!.ask?.questions?.length ?? 0) > 0) lastAsk = i;
  }
  return lastAsk > lastUser ? messages[lastAsk]!.id : null;
}

/** 把整组回答组成一条明确、可自然回放的 user 消息。 */
export function buildAgentAskAnswer(ask: AgentAskPrompt, answers: string[]): string {
  // i18n-exempt: 回答会作为 user 消息发给模型（prompt 文本，不随界面语言变）
  const lines = ["我对这组问题的回答："];
  ask.questions.forEach((question, index) => {
    lines.push(`${index + 1}. ${question.question}`);
    // i18n-exempt: 同上，回答正文的 prompt 标记
    lines.push(`答：${answers[index]!.trim()}`);
  });
  return lines.join("\n");
}

/** ask_user 的独立批量回答区：不嵌入聊天气泡，全部答完后一次提交。
 *  跳过=不回答：只把面板收起（onSkip 由父级本地记状态），不给 Agent 发任何消息。 */
export function AgentAskPanel({
  ask,
  disabled,
  onSubmit,
  onSkip,
}: {
  ask: AgentAskPrompt;
  disabled: boolean;
  onSubmit: (answer: string) => void;
  onSkip: () => void;
}) {
  const m = useMessages();
  const a = m.editors.agent.ask;
  const [answers, setAnswers] = useState<string[]>(() => ask.questions.map(() => ""));
  const answered = answers.filter((answer) => answer.trim()).length;
  const complete = ask.questions.length > 0 && answered === ask.questions.length;

  const setAnswer = (index: number, value: string) => {
    setAnswers((current) => current.map((answer, i) => (i === index ? value : answer)));
  };

  return (
    <section className="agent-ask-panel" aria-label={a.ariaLabel}>
      <header className="agent-ask-panel-head">
        <div>
          <strong>{a.title}</strong>
          <span>{a.hint}</span>
        </div>
        <span className="agent-ask-progress">{answered} / {ask.questions.length}</span>
      </header>

      <div className="agent-ask-questions">
        {ask.questions.map((question, questionIndex) => (
          <fieldset className="agent-ask-question" key={`${questionIndex}-${question.question}`}>
            <legend>
              <span>{questionIndex + 1}</span>
              {question.question}
            </legend>
            <div className="agent-ask-options">
              {question.options.map((option) => {
                const selected = answers[questionIndex] === option.label;
                return (
                  <button
                    key={option.label}
                    type="button"
                    className={`agent-ask-option ${selected ? "selected" : ""}`}
                    aria-pressed={selected}
                    disabled={disabled}
                    onClick={() => setAnswer(questionIndex, option.label)}
                  >
                    <span className="agent-ask-option-mark" aria-hidden="true" />
                    <span>
                      <span className="agent-ask-option-label">{option.label}</span>
                      {option.description && <span className="agent-ask-option-desc">{option.description}</span>}
                    </span>
                  </button>
                );
              })}
            </div>
            <input
              className="agent-ask-custom"
              type="text"
              value={question.options.some((option) => option.label === answers[questionIndex]) ? "" : answers[questionIndex]}
              disabled={disabled}
              placeholder={a.customPlaceholder}
              aria-label={fmt(a.customAria, { question: question.question })}
              onChange={(event) => setAnswer(questionIndex, event.target.value)}
            />
          </fieldset>
        ))}
      </div>

      <footer className="agent-ask-panel-foot">
        <span>{complete ? a.allAnswered : fmt(a.remaining, { n: ask.questions.length - answered })}</span>
        <div className="agent-ask-panel-actions">
          <button
            type="button"
            disabled={disabled}
            title={a.skipTitle}
            onClick={onSkip}
          >
            {a.skip}
          </button>
          <button
            type="button"
            className="primary"
            disabled={disabled || !complete}
            onClick={() => onSubmit(buildAgentAskAnswer(ask, answers))}
          >
            {a.submitAll}
          </button>
        </div>
      </footer>
    </section>
  );
}
