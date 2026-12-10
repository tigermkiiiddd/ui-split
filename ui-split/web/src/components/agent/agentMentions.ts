import type { AgentMessageMention } from "../../api";

interface MentionMatch {
  from: number;
  to: number;
  mention: AgentMessageMention;
}

const beforeBoundary = /[\s([{（【《“‘]/;
const afterBoundary = /[\s,.;!?，。！？、；：)\]}）】》”’]/;

/**
 * 从正文里找仍然成立的节点引用。每个位置优先匹配最长标题，避免
 * @角色设定 同时误命中 @角色。
 */
function mentionMatches(text: string, mentions: AgentMessageMention[]): MentionMatch[] {
  const candidates = [...mentions]
    .filter((m) => m.nodeId && m.label)
    .sort((a, b) => b.label.length - a.label.length);
  const matches: MentionMatch[] = [];

  for (let i = 0; i < text.length; ) {
    if (text[i] !== "@" || (i > 0 && !beforeBoundary.test(text[i - 1]!))) {
      i++;
      continue;
    }
    const hit = candidates.find((m) => {
      const token = "@" + m.label;
      if (!text.startsWith(token, i)) return false;
      const end = i + token.length;
      return end === text.length || afterBoundary.test(text[end]!);
    });
    if (!hit) {
      i++;
      continue;
    }
    const to = i + hit.label.length + 1;
    matches.push({ from: i, to, mention: hit });
    i = to;
  }
  return matches;
}

/** 输入被编辑后，只留下正文里仍然存在的明确节点引用。 */
export function activeAgentMentions(
  text: string,
  mentions: AgentMessageMention[]
): AgentMessageMention[] {
  const active = new Set(mentionMatches(text, mentions).map((m) => `${m.mention.nodeId}\n${m.mention.label}`));
  return mentions.filter((m, i) => {
    const key = `${m.nodeId}\n${m.label}`;
    return active.has(key) && mentions.findIndex((x) => `${x.nodeId}\n${x.label}` === key) === i;
  });
}

function escapeMarkdownLabel(label: string): string {
  return label.replace(/[\\\[\]]/g, "\\$&");
}

/** 把已持久化的节点引用变成专用 Markdown 链接；AgentMarkdown 会把这种链接画成胶囊。 */
export function agentMentionMarkdown(text: string, mentions: AgentMessageMention[]): string {
  const matches = mentionMatches(text, mentions);
  if (!matches.length) return text;
  let out = "";
  let cursor = 0;
  for (const match of matches) {
    out += text.slice(cursor, match.from);
    out += `[@${escapeMarkdownLabel(match.mention.label)}](#agent-node-${encodeURIComponent(match.mention.nodeId)})`;
    cursor = match.to;
  }
  return out + text.slice(cursor);
}
