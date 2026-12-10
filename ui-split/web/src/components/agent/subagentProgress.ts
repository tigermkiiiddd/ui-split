import type { AgentChatMessage } from "../../api";
import { msg } from "../../i18n/messages";

/**
 * 子代理（专家）进度 → 子代理视图的纯分组逻辑。
 *
 * 后端把进度落成 role=subagent 的逐条消息（带 agentId/段落/种类），本模块把同一
 * **agentId** 的全部消息聚成一位专家的完整记录：段落（一次派单/一次 subagent_send 续段）
 * 升序排列，段内条目按落盘时间序。视图侧再按这些分组画列表与正文。
 *
 * 同类型专家可并发多实例（各有独立 agentId、无去重），所以分组键是实例 id 而非专家名。
 */

/** 进度卡种类（后端 SubagentProgressEvent.Kind 的单源映射）。
 * in/report/reply 是**对话内容事件**（Text=正文，渲染成气泡）：in=主 Agent 发来的任务书/指令，
 * report/reply=子代理返回正文；其余是状态/过程事件。 */
export type SubagentEventKind =
  | "start"
  | "queue"
  | "in"
  | "narration"
  | "tool"
  | "compact"
  | "report"
  | "reply"
  | "done"
  | "error"
  | "cancelled"
  | "interrupted"
  | string;

/** 子代理返回正文事件：上报（让出控制权）与段终交付。 */
export function isReturnKind(kind: SubagentEventKind): boolean {
  return kind === "reply" || kind === "report";
}

/** 对话气泡的角色标签（「主 Agent 指令」=入站，「交付/上报」=出站）。 */
export function contentKindTag(kind: SubagentEventKind): string {
  const tags = msg().editors.agent.subagent.tags;
  if (kind === "in") return tags.instruction;
  if (kind === "reply") return tags.delivery;
  if (kind === "report") return tags.report;
  return tags.returned;
}

/** 对话内容事件（渲染成气泡；其余走 thought/step 卡）。 */
export function isContentKind(kind: SubagentEventKind): boolean {
  return kind === "in" || isReturnKind(kind);
}

export type SubagentStatusKey = "running" | "queued" | "reported" | "interrupted" | "done" | "error" | "cancelled";

/** 状态文案（列表行与段落分隔行共用）：取自 i18n 的 agent.subagent.status。 */
export function subagentStatusLabel(status: SubagentStatusKey): string {
  return msg().editors.agent.subagent.status[status];
}

const KIND_ICON: Record<string, string> = {
  start: "▶",
  queue: "⏳",
  narration: "💬",
  tool: "⚙",
  compact: "🗜",
  report: "📨",
  done: "✔",
  error: "■",
  cancelled: "■",
  interrupted: "⏸",
};

/** 单条进度条目（视图里一张卡）。 */
export interface SubagentProgressItem {
  id: string;
  kind: SubagentEventKind;
  text: string;
  /** 过程事件来自哪一步（流式卡按步让位给落盘条目）；非过程事件为 null。 */
  step: number | null;
}

/** 一个段落（一次派单/一次续段）。 */
export interface SubagentSegment {
  segment: number;
  status: SubagentStatusKey;
  items: SubagentProgressItem[];
}

/** 一位专家实例的全部记录（列表一行）。 */
export interface SubagentGroup {
  agentId: string;
  title: string;
  /** 最新段落的状态（列表行状态徽标）。 */
  status: SubagentStatusKey;
  /** 段落升序（第 1 段在前）。 */
  segments: SubagentSegment[];
  itemCount: number;
  toolCount: number;
  /** 最新一条返回正文（列表行预览用；null=还没有交付/上报）。 */
  lastReturn: string | null;
  /** 最后一条进度的时间戳（排序用）。 */
  lastAt: number;
}

export function subagentKindIcon(kind: SubagentEventKind): string {
  return KIND_ICON[kind] ?? "•";
}

/** 段落/专家状态派生：从后往前找最近的终态；都没到终态时看是否仍在排队。 */
export function subagentItemsStatus(items: SubagentProgressItem[]): SubagentStatusKey {
  for (let i = items.length - 1; i >= 0; i -= 1) {
    switch (items[i]!.kind) {
      case "done":
        return "done";
      case "error":
        return "error";
      case "cancelled":
        return "cancelled";
      case "interrupted":
        return "interrupted";
      case "report":
        return "reported";
    }
  }
  return items[items.length - 1]?.kind === "queue" ? "queued" : "running";
}

/** 会话消息里全部子代理进度聚成专家列表（按最后活动倒序：最近干活的排最上）。 */
export function collectSubagents(messages: AgentChatMessage[]): SubagentGroup[] {
  const byAgent = new Map<string, { group: SubagentGroup; segments: Map<number, SubagentSegment> }>();
  for (const message of messages) {
    const meta = message.subagent;
    if (message.role !== "subagent" || !meta?.agentId) continue;
    let entry = byAgent.get(meta.agentId);
    if (!entry) {
      entry = {
        group: {
          agentId: meta.agentId,
          title: "",
          status: "running",
          segments: [],
          itemCount: 0,
          toolCount: 0,
          lastReturn: null,
          lastAt: 0,
        },
        segments: new Map(),
      };
      byAgent.set(meta.agentId, entry);
    }
    const segmentNo = meta.segment > 0 ? meta.segment : 1;
    let segment = entry.segments.get(segmentNo);
    if (!segment) {
      segment = { segment: segmentNo, status: "running", items: [] };
      entry.segments.set(segmentNo, segment);
    }
    segment.items.push({ id: message.id, kind: meta.kind ?? "", text: message.text, step: meta.step ?? null });
    if (meta.title) entry.group.title = meta.title;
    entry.group.itemCount += 1;
    if (meta.kind === "tool") entry.group.toolCount += 1;
    if (isReturnKind(meta.kind ?? "")) entry.group.lastReturn = message.text;
    if (message.createdAt > entry.group.lastAt) entry.group.lastAt = message.createdAt;
  }

  const groups: SubagentGroup[] = [];
  for (const entry of byAgent.values()) {
    const segments = [...entry.segments.values()].sort((a, b) => a.segment - b.segment);
    for (const segment of segments) segment.status = subagentItemsStatus(segment.items);
    const group = entry.group;
    group.segments = segments;
    group.status = segments[segments.length - 1]?.status ?? "running";
    groups.push(group);
  }
  return groups.sort((a, b) => b.lastAt - a.lastAt);
}
