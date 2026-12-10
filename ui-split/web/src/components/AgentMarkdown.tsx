import { memo, useMemo, useState, type ComponentProps } from "react";
import ReactMarkdown from "react-markdown";
import remarkGfm from "remark-gfm";
import type { AgentMessageMention } from "../api";
import { agentMentionMarkdown } from "./agent/agentMentions";
import { useMessages } from "../i18n/useMessages";

/** 从 react-markdown 的 children（嵌套元素树）里提取纯文本——代码块复制用。 */
function nodeText(node: unknown): string {
  if (node == null || typeof node === "boolean") return "";
  if (typeof node === "string" || typeof node === "number") return String(node);
  if (Array.isArray(node)) return node.map(nodeText).join("");
  const props = (node as { props?: { children?: unknown } }).props;
  return props ? nodeText(props.children) : "";
}

/** 代码块容器：右上角常驻复制按钮（agent 对话里的 ``` 围栏代码）。 */
function PreWithCopy({ children }: ComponentProps<"pre"> & { node?: unknown }) {
  const m = useMessages().panels;
  const [copied, setCopied] = useState(false);
  const onCopy = () => {
    const code = nodeText(children).replace(/\n$/, "");
    navigator.clipboard
      .writeText(code)
      .then(() => {
        setCopied(true);
        setTimeout(() => setCopied(false), 1500);
      })
      .catch(() => {
        /* 剪贴板权限被拒：静默（用户仍可手选文本复制） */
      });
  };
  return (
    <div className="agent-md-code">
      <button type="button" className="agent-md-code-copy" title={m.agentMarkdown.copyCode} onClick={onCopy}>
        {copied ? m.agentMarkdown.copied : m.agentMarkdown.copy}
      </button>
      <pre>{children}</pre>
    </div>
  );
}

function AgentLink({ href, children, ...props }: ComponentProps<"a"> & { node?: unknown }) {
  const m = useMessages().panels;
  if (href?.startsWith("#agent-node-")) {
    return (
      <span className="agent-node-mention" title={m.agentMarkdown.nodeMention}>
        {children}
      </span>
    );
  }
  return (
    <a href={href} {...props}>
      {children}
    </a>
  );
}

/** Agent 对话气泡：Markdown（GFM）富文本；不启用 raw HTML。
 *  memo 避免会话控制态变化时重复解析全部历史消息；流式卡在终稿前只渲染纯文本。 */
export const AgentMarkdown = memo(function AgentMarkdown({
  text,
  mentions = [],
}: {
  text: string;
  mentions?: AgentMessageMention[];
}) {
  const components = useMemo(() => ({ pre: PreWithCopy, a: AgentLink }), []);
  const renderedText = useMemo(() => agentMentionMarkdown(text, mentions), [text, mentions]);
  return (
    <div className="agent-md">
      <ReactMarkdown remarkPlugins={[remarkGfm]} components={components}>
        {renderedText}
      </ReactMarkdown>
    </div>
  );
});
