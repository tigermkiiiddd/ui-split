import { useEffect, useRef } from "react";

/**
 * SSE 服务端事件（棒3 契约，GET /api/events 的 data JSON）：
 * - scope=screens/tasks/uisplit/drafts/providers：对应资源有变更（失效→回源 API 重取，事件本身不带 payload）；
 * - scope=reset：服务端缓冲盖不住缺口，收到后抛弃本地态全量重取，并以 seq 为新基线；
 * - screenId/taskId 按 scope 给（ui-split 后端：screenId 走 EventHub 的 canvasId 字段位），不适用为 null。
 * - scope=providers：providers.json / .env 变更（手改文件热重载或设置页保存），
 *   前端据此失效 provider 缓存，让模型下拉跟上——不带 screenId（全局配置）。
 * - scope=screens：界面清单/布局有变更（本产品的 scope，ui-split 后端播）。
 * - scope=agent：Agent 会话事件（后端 agent 链路移植后启用；字段形状与老仓库同族）。
 */
export interface ServerEvent {
  seq: number;
  scope: "screens" | "tasks" | "providers" | "reset" | "drafts" | "uisplit" | "agent";
  screenId: string | null;
  taskId: string | null;
  rev?: number | null;
  commandId?: string | null;
  /** scope=agent：started|step|usage|final|error|token|session|subagent-token */
  agentKind?: string | null;
  /** scope=agent & agentKind=token：JSON 字符串，解析为 { contentDelta, reasoningDelta }
   *  subagent-token：{ agentId, segment, step, contentDelta?, reasoningDelta?, resetStream?, notice? }（纯展示，不落库） */
  payload?: string | null;
}

type Handler = (ev: ServerEvent) => void;

/**
 * 页面级单通道：多个 useServerEvents 共享一条 EventSource，避免 App/GraphContext/FileTree
 * 各开一条造成 reset 风暴与多余连接。首个订阅者建连后**常驻整页生命周期**：
 * 中途订阅数瞬时归零（组件切换/重挂载）不拆线——曾按"末订户拆连"实现，
 * 结果每次切标签都产生一次断开-重连，后端日志刷假"客户端断开"，还可能撞出写半截 500。
 */
const subscribers = new Set<Handler>();
let es: EventSource | null = null;
let lastSeq = 0;
let retryTimer: number | undefined;

function broadcast(ev: ServerEvent): void {
  for (const h of [...subscribers]) h(ev);
}

function connect(): void {
  if (es) return;
  const url = lastSeq > 0 ? `/api/events?since=${lastSeq}` : "/api/events";
  es = new EventSource(url);
  es.onmessage = (msg) => {
    try {
      const ev = JSON.parse(msg.data) as ServerEvent;
      if (typeof ev.seq !== "number") return;
      // reset 也可能与最后一条正常事件同 seq（慢订阅者溢出），或在后端重启后回到较小 seq；
      // 两种情况都必须交给上层全量对账，并重新建立序号基线。
      if (ev.scope === "reset") {
        lastSeq = ev.seq;
        broadcast(ev);
        return;
      }
      // 重连补发、浏览器/HMR 的迟到帧都可能让同一 seq 再到一次。重复广播会把
      // 本端 command 的首次确认变成第二次“外部写”，继而触发整画布回源风暴。
      if (ev.seq <= lastSeq) return;
      lastSeq = ev.seq;
      broadcast(ev);
    } catch {
      /* 坏事件忽略，不拖死订阅 */
    }
  };
  es.onerror = () => {
    // 真断线：2s 后带 ?since=<lastSeq> 重连补发缺口；此刻暂无订阅者则不再自动重试，
    // 等下次有人订阅时由 ensureConnected 重建
    es?.close();
    es = null;
    if (subscribers.size > 0) {
      retryTimer = globalThis.setTimeout(connect, 2000) as unknown as number;
    }
  };
}

function ensureConnected(): void {
  globalThis.clearTimeout(retryTimer);
  retryTimer = undefined;
  if (!es) connect();
}

/** 当前订户数（单通道 fan-out；测试用）。 */
export function serverEventSubscriberCount(): number {
  return subscribers.size;
}

/** 模块级订阅：返回取消函数。hook 与测试共用，保证页面只有一条 EventSource。 */
export function subscribeServerEvents(onEvent: Handler): () => void {
  subscribers.add(onEvent);
  ensureConnected();
  return () => {
    subscribers.delete(onEvent);
    // 不拆线：通道与页面同生命周期，避免瞬时零订阅造成的频繁断开重连
  };
}

/**
 * 订阅后端变更事件（棒4：前端唯一变更通道，轮询全删）。
 * - 多组件共用一条 EventSource（模块单例 fan-out）；
 * - 首连不带 since（只收新事件）；断线 2s 后带 ?since=<lastSeq> 重连补发缺口；
 * - onEvent 经 ref 转发：处理函数每次渲染换新闭包也不触发重连。
 */
export function useServerEvents(onEvent: (ev: ServerEvent) => void): void {
  const handlerRef = useRef(onEvent);
  handlerRef.current = onEvent;

  useEffect(() => subscribeServerEvents((ev) => handlerRef.current(ev)), []);
}
