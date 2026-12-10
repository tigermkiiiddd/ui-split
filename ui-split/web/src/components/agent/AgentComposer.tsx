import { useImperativeHandle, useRef, useState, type FormEvent, type KeyboardEvent, type RefObject } from "react";
import { useMessages } from "../../i18n/useMessages";

export interface AgentComposerHandle {
  /** 编辑历史消息：用给定正文重填输入框（reedit 流程用）。 */
  setDraft: (text: string) => void;
}

interface AgentComposerProps {
  busy: boolean;
  disabled: boolean;
  /** 输入框重填句柄（reedit 用）；必传，父组件持 AgentComposerHandle ref。 */
  handleRef: RefObject<AgentComposerHandle | null>;
  onSubmit: (text: string) => void;
  onCancelRun: () => void;
}

/**
 * Agent 输入框（表单层）：正文交给 textarea 原生持有——
 * 普通打字不触发 React commit，也不牵动消息列表的整幅重渲染。
 * （老仓库的 @节点引用菜单随画布概念不移植；附图走参考图库同因，均无承载不声明。）
 */
export function AgentComposer({ busy, disabled, handleRef, onSubmit, onCancelRun }: AgentComposerProps) {
  // 正文由 textarea 原生持有。若使用受控 value，每个字符都必须等 React commit 才能显示；
  // Agent 同时流式吐字时，主线程上的消息更新会把这次 commit 推迟，形成肉眼可见的输入延迟。
  // React 这里只保存影响周边 UI 的「是否有正文」，且只在空/非空边界变化时更新。
  const m = useMessages();
  const c = m.editors.agent.composer;
  const [hasText, setHasText] = useState(false);
  const hasTextRef = useRef(false);
  const taRef = useRef<HTMLTextAreaElement>(null);

  useImperativeHandle(
    handleRef,
    () => ({
      setDraft: (text: string) => {
        if (taRef.current) taRef.current.value = text;
        const nextHasText = text.trim().length > 0;
        hasTextRef.current = nextHasText;
        setHasText(nextHasText);
      },
    }),
    []
  );

  const submit = () => {
    if (busy || disabled) return;
    const ta = taRef.current;
    const text = ta?.value ?? "";
    if (!text.trim()) return;
    if (ta) ta.value = "";
    if (hasTextRef.current) {
      hasTextRef.current = false;
      setHasText(false);
    }
    onSubmit(text);
  };

  const onSubmitForm = (e: FormEvent) => {
    e.preventDefault();
    submit();
  };

  const onInputChange = (value: string) => {
    const nextHasText = value.trim().length > 0;
    if (hasTextRef.current !== nextHasText) {
      hasTextRef.current = nextHasText;
      setHasText(nextHasText);
    }
  };

  const onKeyDown = (e: KeyboardEvent<HTMLTextAreaElement>) => {
    if (e.key !== "Enter" || e.shiftKey) return;
    e.preventDefault();
    submit();
  };

  return (
    <form className="agent-form" onSubmit={onSubmitForm}>
      <textarea
        ref={taRef}
        rows={5}
        onChange={(e) => onInputChange(e.target.value)}
        onKeyDown={onKeyDown}
        placeholder={busy ? c.running : c.placeholder}
        disabled={disabled}
        autoComplete="off"
      />
      {busy ? (
        <button type="button" className="agent-stop" onClick={onCancelRun}>
          {c.stop}
        </button>
      ) : (
        <button type="submit" disabled={!hasText || disabled}>
          {c.send}
        </button>
      )}
    </form>
  );
}
