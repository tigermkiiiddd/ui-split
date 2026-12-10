import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import {
  agentRunCancel,
  agentRunUsageGet,
  agentRunStart,
  compactAgentSession,
  createAgentSession,
  deleteAgentSession,
  fetchProviders,
  getAgentSession,
  listAgentSessions,
  postAgentSessionMessage,
  truncateAgentSession,
  type AgentChatMessage,
  type AgentRunUsage,
  type AgentSessionMeta,
} from "../../api";
import { useServerEvents } from "../../hooks/useServerEvents";
import { useAgentRunRegistry } from "../../hooks/useAgentRuns";
import { modelOptionsOf, splitModelValue, type ModelOption } from "../../graph/modelOptions";
import {
  loadAgentReasoningEffort,
  loadAgentModel,
  loadLastAgentSessionId,
  saveAgentReasoningEffort,
  saveAgentModel,
  saveLastAgentSessionId,
  type AgentReasoningEffort,
} from "../../session";
import { applySubagentToken } from "./subagentStream";
import {
  cachedSessionMessages,
  evictSessionMessages,
  sessionCursor,
  storeSessionMessages,
} from "./sessionCache";
import { msg } from "../../i18n/messages";
import { fmt } from "../../i18n/format";

export interface AgentCompactionView {
  state: string;
  canCompact: boolean;
  reason?: string | null;
  error?: string | null;
}

/**
 * 发送一轮消息的附带项。ui-split 口径：附图/@节点引用是老仓库画布的概念（参考图库按画布挂），
 * 界面产品没有这套承载，先不声明——后端 agent 链路移植时按 screens 契约重新定义附带项。
 */
export interface AgentSendOptions {
  /** rerun/edit 重发：本轮不再追加 user 消息（原文已在历史里）。 */
  skipAppend?: boolean;
}

/**
 * Agent 对话的唯一前端状态源（会话清单 / 当前会话消息 / 运行态 / 模型与推理档 / SSE 回源）。
 * 权威在后端，这里只是回源缓存 + 动作入口；挂多少个对话视图（图层编辑器面板坞等）
 * 都读这一份，SSE 也只订阅一次——不允许任何视图自己再起一套会话状态。
 *
 * ui-split 身份：会话按 screenId 隔离（老仓库按 project+canvas）。没有选定界面时用占位身份
 * {@link AGENT_NO_SCREEN_SCOPE}（"default"，与 App/LayerEditor 的既有占位口径同一个值）——
 * agent 是主角，先聊需求/出 JSON bbox 版面不需要先有界面；只有真正要绑定界面的工具
 * （ui_split_*）才在该工具调用时报「界面不存在/未指定」，不在输入层挡人。
 */
export interface AgentConversation {
  /** 会话挂的界面 id；无界面时是占位 {@link AGENT_NO_SCREEN_SCOPE}（聊天照常可用）。 */
  screenId: string;
  sessions: AgentSessionMeta[];
  sessionId: string | null;
  /** 全部展示消息（含子代理进度 role=subagent，子代理视图要用）。 */
  messages: AgentChatMessage[];
  /** 主对话只看主 Agent 的消息：子代理进度归子代理视图，不混进对话流。 */
  mainMessages: AgentChatMessage[];
  runningSessionIds: readonly string[];
  /** 显示中会话有没有活跃 run。 */
  busy: boolean;
  compactionView: AgentCompactionView;
  compactionNotice: string | null;
  lastUsage: AgentRunUsage | undefined;
  /** 所选编排模型的上下文上限；「默认」不指定具体模型时为 null（前端不猜上限）。 */
  ctxMax: number | null;
  textModels: ModelOption[];
  modelValue: string;
  setModelValue: (value: string) => void;
  reasoningEffort: AgentReasoningEffort;
  setReasoningEffort: (value: AgentReasoningEffort) => void;
  /** 所选模型声明的推理档位（未声明 = 空数组）。 */
  declaredEfforts: string[];
  effortChoices: AgentReasoningEffort[];
  /** 新建会话并切过去；返回是否真的建了（无界面/运行中不建）。 */
  newSession: () => Promise<boolean>;
  pickSession: (sessionId: string) => Promise<boolean>;
  /** 按行删除会话（无需先选中）；返回是否删成。 */
  deleteSession: (sessionId: string) => Promise<boolean>;
  compact: () => Promise<void>;
  send: (line: string, opts?: AgentSendOptions) => Promise<void>;
  cancelRun: () => Promise<void>;
  rerun: (messageId: string, text: string) => Promise<void>;
  /** 「编辑重发」的截断步：截掉该条及之后；成功后由视图把原文填回自己的输入框。 */
  truncateForReedit: (messageId: string) => Promise<boolean>;
  /** 最近一次发送失败的原因（下次发送前清空）；显示在输入框上方，不依赖写入会话记录（没登录时那也写不进去）。 */
  sendError: string | null;
}

const AgentConversationContext = createContext<AgentConversation | null>(null);

/**
 * 没有选定界面时 Agent 会话挂的占位身份。
 * 取自产品既有约定（App 打开编辑器用 `active?.screenId ?? "default"`；LayerEditor 把
 * "default" 当「尚未选定界面」的占位值）——不是新发明的身份概念。
 * 后端 /api/agent/* 的 screenId（HTTP 契约落在 projectId 参数位）只用于会话隔离与归属校验，
 * 不校验界面在 screens 表里存在，因此无界面时聊天/会话 CRUD 全部照常。
 */
export const AGENT_NO_SCREEN_SCOPE = "default";

/** 当前界面有没有 Agent 对话可挂（外层有 Provider）。没有就别声明对话入口——能力无承载不展示。 */
export function useAgentConversationAvailable(): boolean {
  return useContext(AgentConversationContext) !== null;
}

export function useAgentConversation(): AgentConversation {
  const ctx = useContext(AgentConversationContext);
  // i18n-exempt: 开发者用的编程错误信息（抛给调用方排查，不是界面文案）
  if (!ctx) throw new Error("useAgentConversation 必须在 AgentConversationProvider 内使用");
  return ctx;
}

export function AgentConversationProvider({
  screenId,
  onScreenMoved,
  enabled = true,
  syncing = false,
  children,
}: {
  /** 会话挂的界面 id；null = 没有选定界面（会话挂 {@link AGENT_NO_SCREEN_SCOPE}，聊天照常可用）。 */
  screenId: string | null;
  /** agent 新建界面、当前会话已改挂过去时调用：外层切到该界面。 */
  onScreenMoved?: (screenId: string) => void;
  /** false = 启动恢复（后端从本地工程快照回填会话）未完成前不加载会话，避免先建出空会话。 */
  enabled?: boolean;
  /** 当前选中的界面还在从本地备份同步：发送被拒，提示稍等（不挂到占位界面上跑）。 */
  syncing?: boolean;
  children: ReactNode;
}) {
  // 无界面 → 占位身份。只在这一处兜底，下游所有按 screenId 寻址的会话动作都自然可用。
  const scope = screenId ?? AGENT_NO_SCREEN_SCOPE;
  const [sessions, setSessions] = useState<AgentSessionMeta[]>([]);
  const [sessionId, setSessionId] = useState<string | null>(null);
  const [messages, setMessages] = useState<AgentChatMessage[]>([]);
  const [compactionView, setCompactionView] = useState<AgentCompactionView>(() => ({
    state: "idle",
    canCompact: false,
    reason: msg().editors.agent.compaction.notLoaded,
  }));
  const [compactionNotice, setCompactionNotice] = useState<string | null>(null);
  const [sendError, setSendError] = useState<string | null>(null);
  // run 态按会话跟踪：切界面不丢 run，busy = 显示中会话有没有活跃 run
  const { runningSessionIds, beginRun, attachRunId, applyTokenDelta, stopRun, endRun, getRun, listRuns, findSessionByRunId } =
    useAgentRunRegistry();
  const busy = sessionId != null && runningSessionIds.includes(sessionId);
  const [reasoningEffort, setReasoningEffortState] = useState<AgentReasoningEffort>(() => loadAgentReasoningEffort());
  const [modelValue, setModelValueState] = useState<string>(() => loadAgentModel());
  const [textModels, setTextModels] = useState<ModelOption[]>([]);
  // 每会话最新一轮 LLM usage（上下文/缓存命中/输出），final 事件回源 run 快照取
  const [usageBySession, setUsageBySession] = useState<Record<string, AgentRunUsage>>({});
  const lastUsage = sessionId ? usageBySession[sessionId] : undefined;

  const setModelValue = useCallback((value: string) => {
    setModelValueState(value);
    saveAgentModel(value);
  }, []);
  const setReasoningEffort = useCallback((value: AgentReasoningEffort) => {
    setReasoningEffortState(value);
    saveAgentReasoningEffort(value);
  }, []);

  // 当前所选编排模型的上下文上限（/api/providers capabilities.maxContextTokens）；
  // 「默认」不指定具体模型，前端不猜上限，此时只显示绝对 token 不显示百分比。
  const ctxMax = (() => {
    if (!modelValue) return null;
    const n = lastUsage?.maxContextTokens ?? textModels.find((o) => o.value === modelValue)?.model.capabilities?.maxContextTokens;
    return n && n > 0 ? n : null;
  })();
  // 推理档选项按所选模型声明渲染（档位表单源在 providers.json capabilities）：
  // 声明了档位表 → none + 声明档；未声明 → 通用四档（云端模型不约束）。
  const declaredEfforts = useMemo(
    () =>
      (modelValue ? textModels.find((o) => o.value === modelValue)?.model.capabilities?.reasoningEffortOptions : null)?.filter(
        Boolean
      ) ?? [],
    [modelValue, textModels]
  );
  const effortChoices = useMemo<AgentReasoningEffort[]>(
    () => (declaredEfforts.length > 0 ? ["none", ...declaredEfforts] : ["none", "low", "medium", "high"]),
    [declaredEfforts]
  );
  // 持久化的档位不在当前模型选项里（换模型/档位表变更/旧值失效）→ 归 none（用模型默认档，后端夹档继续兜底）。
  useEffect(() => {
    if (!effortChoices.includes(reasoningEffort)) setReasoningEffort("none");
  }, [effortChoices, reasoningEffort, setReasoningEffort]);
  const mainMessages = useMemo(() => messages.filter((m) => m.role !== "subagent"), [messages]);

  // 加载可选编排模型（type=text，数据源 = GET /api/providers，前端不写死）。
  // 旧选择在 providers.json 里被删时不做静默回退：保留原值并标「已失效」，
  // 由后端报错如实暴露，用户自己决定换哪个。
  useEffect(() => {
    let alive = true;
    void fetchProviders()
      .then((r) => {
        if (!alive) return;
        setTextModels(modelOptionsOf(r.providers, "text"));
      })
      .catch(() => {});
    return () => {
      alive = false;
    };
  }, []);

  const sessionIdRef = useRef<string | null>(null);
  sessionIdRef.current = sessionId;
  // 会话身份恒有值（无界面时是占位身份），这里给 SSE 回调取最新值用。
  const screenIdRef = useRef(scope);
  screenIdRef.current = scope;

  const refreshSessions = useCallback(async (sid0: string) => {
    const list = await listAgentSessions(sid0);
    setSessions(Array.isArray(list) ? list : []);
    return list;
  }, []);

  /**
   * 拉取会话并更新缓存与展示态：有缓存走增量游标（后端校验末条 id，失配自动回落全量），
   * 无缓存全量。增量拼装结果与后端 total 对不上时全量重拉一次兜底。
   * 拉取期间用户已切走（sid 不是当前会话）时只更新缓存，不抖动界面。
   */
  const pullSession = useCallback(async (sid0: string, sid: string) => {
    const cached = cachedSessionMessages(sid);
    const data = await getAgentSession(sid0, sid, cached ? sessionCursor(cached) : undefined);
    // 无新增（step 事件与落盘卡不完全同步时会空拉）→ 不重建数组、不 setMessages：
    // 空 delta 换新引用会白付一次上千条卡的全量 reconcile，run 期间这种空拉并不少见。
    const hasFresh = data.reset || !cached || data.messages.length > 0;
    const merged = data.reset || !cached ? data.messages : hasFresh ? [...cached, ...data.messages] : cached;
    if (!data.reset && merged.length !== data.total) {
      const full = await getAgentSession(sid0, sid);
      storeSessionMessages(sid, full.messages);
      if (sessionIdRef.current === sid) {
        setMessages(full.messages);
        setCompactionView({
          state: full.compactionState ?? "idle",
          canCompact: full.canCompact === true,
          reason: full.compactionUnavailableReason,
          error: full.compactionError,
        });
        if (full.compactionState === "failed" && full.compactionError)
          setCompactionNotice(fmt(msg().editors.agent.compaction.failed, { message: full.compactionError }));
      }
      return;
    }
    storeSessionMessages(sid, merged);
    if (sessionIdRef.current === sid) {
      // 空 delta 且引用未变时跳过 setMessages（见上：省掉一次全量 reconcile)。
      if (merged !== cached || data.reset) setMessages(merged);
      setCompactionView({
        state: data.compactionState ?? "idle",
        canCompact: data.canCompact === true,
        reason: data.compactionUnavailableReason,
        error: data.compactionError,
      });
      if (data.compactionState === "failed" && data.compactionError)
        setCompactionNotice(fmt(msg().editors.agent.compaction.failed, { message: data.compactionError }));
    }
  }, []);

  const openSession = useCallback(
    async (sid0: string, sid: string) => {
      setSessionId(sid);
      setCompactionView({ state: "idle", canCompact: false, reason: msg().editors.agent.compaction.loading });
      setCompactionNotice(null);
      saveLastAgentSessionId(sid0, sid);
      const cached = cachedSessionMessages(sid);
      // 缓存命中先秒开，随后增量补齐；未命中由 pullSession 全量拉
      if (cached) setMessages(cached);
      await pullSession(sid0, sid);
    },
    [pullSession]
  );

  const ensureSession = useCallback(
    async (sid0: string) => {
      const list = await refreshSessions(sid0);
      const last = loadLastAgentSessionId(sid0);
      const pick = (last && list.some((s) => s.sessionId === last) ? last : null) ?? list[0]?.sessionId ?? null;
      if (pick) {
        await openSession(sid0, pick);
        return pick;
      }
      const created = await createAgentSession(sid0);
      await refreshSessions(sid0);
      await openSession(sid0, created.sessionId);
      return created.sessionId;
    },
    [openSession, refreshSessions]
  );

  // 切界面：加载该界面自己的会话列表与上次会话（对话按界面隔离）。
  // 无界面时挂在占位身份上照常建会话——agent 要在「什么都没有」时就能先聊需求、出版面。
  useEffect(() => {
    if (!enabled) return;
    setSessions([]);
    setSessionId(null);
    setMessages([]);
    void ensureSession(scope).catch((e) => console.error("agent session load", e));
  }, [scope, ensureSession, enabled]);

  // 会话正文回源：只拉当前会话消息。会话清单（列表侧栏）不在这里刷——run 期间每个 step
  // 落盘都会走到这里，此前附带的清单刷新让后端秒级大查询按 500ms 节奏连发，是整机卡顿的元凶；
  // 清单只在终态/用户动作（提交、重跑、编辑、外部建删会话）时刷。
  const reloadActiveSession = useCallback(async () => {
    const sid0 = screenIdRef.current;
    const sid = sessionIdRef.current;
    if (!sid) return;
    await pullSession(sid0, sid);
  }, [pullSession]);

  // 会话回源风暴闸：一轮 run 会产生多条落盘事件（step 逐卡），500ms 内合并成一次拉取
  const reloadTimerRef = useRef<number | null>(null);
  const cancelScheduledReload = useCallback(() => {
    if (reloadTimerRef.current != null) {
      globalThis.clearTimeout(reloadTimerRef.current);
      reloadTimerRef.current = null;
    }
  }, []);
  const scheduleSessionReload = useCallback(() => {
    if (reloadTimerRef.current != null) return;
    reloadTimerRef.current = globalThis.setTimeout(() => {
      reloadTimerRef.current = null;
      void reloadActiveSession().catch(() => {});
    }, 500);
  }, [reloadActiveSession]);

  // usage 回源按会话串行化：同一会话后到的 SSE 事件使先前请求失效，避免旧快照覆盖新实测值。
  // 走 usageOnly 轻量出口：只要一行 token 实测值，不拉整份 run 快照（含每步全文，单 run 可 180KB）。
  const usageFetchSeqRef = useRef<Record<string, number>>({});
  const refreshRunUsage = useCallback((sid: string, rid: string) => {
    const seq = (usageFetchSeqRef.current[sid] ?? 0) + 1;
    usageFetchSeqRef.current[sid] = seq;
    void agentRunUsageGet(screenIdRef.current, rid)
      .then((snap) => {
        if (usageFetchSeqRef.current[sid] !== seq || !snap.usage) return;
        setUsageBySession((prev) => ({ ...prev, [sid]: snap.usage! }));
      })
      .catch(() => {});
  }, []);

  useServerEvents((ev) => {
    // SSE 断线重连/订阅积压溢出时后端先发 reset：一轮 run 的上千条 token 事件可能已把
    // final/error 从服务端补发缓冲里挤掉，busy 会话永远等不到终态就会假卡死——
    // 这里对每个挂着的 run 回源快照对账，已终态的摘除（事件驱动兜底，非轮询）。
    if (ev.scope === "reset") {
      const sid0 = screenIdRef.current;
      for (const [sid, st] of listRuns()) {
        if (!st.runId) continue;
        void agentRunUsageGet(sid0, st.runId)
          .then((snap) => {
            if (snap.usage) {
              usageFetchSeqRef.current[sid] = (usageFetchSeqRef.current[sid] ?? 0) + 1;
              setUsageBySession((prev) => ({ ...prev, [sid]: snap.usage! }));
            }
            if (snap.status !== "done" && snap.status !== "failed") return;
            if (sid === sessionIdRef.current) void reloadActiveSession().catch(() => {});
            endRun(sid);
          })
          .catch(() => {});
      }
      return;
    }
    if (ev.scope !== "agent") return;
    const sid0 = screenIdRef.current;
    if (ev.screenId !== sid0) return;

    // agent 新建了界面并把会话改挂过去：记住新界面上的这个会话，再让外层切过去（对话跟着走）。
    if (ev.agentKind === "moved") {
      const to = ev.payload ? (JSON.parse(ev.payload) as { screenId?: string }).screenId : undefined;
      if (to && ev.commandId === sessionIdRef.current) {
        saveLastAgentSessionId(to, ev.commandId);
        onScreenMoved?.(to);
      }
      return;
    }

    // token 只喂流式卡，禁止整会话回源——会话 MB 级、token 事件流式级频率，
    // 曾把浏览器打到 ERR_INSUFFICIENT_RESOURCES（请求风暴，画布图片加载全被连累瘫痪）。
    if (ev.agentKind === "token") {
      if (ev.commandId) applyTokenDelta(ev.commandId, ev.taskId ?? null, ev.payload);
      return;
    }
    // 子代理 token 流：同样只喂流式卡（按 agentId+段落 分槽），不触发任何回源。
    if (ev.agentKind === "subagent-token") {
      if (ev.commandId === sessionIdRef.current) applySubagentToken(ev.payload);
      return;
    }

    // 会话清单变更（外部 MCP/Godot 建删会话）：只刷清单，不拽当前会话回源。
    if (ev.agentKind === "session") {
      void refreshSessions(sid0).catch(() => {});
    }

    // 显示中会话的消息落盘（step 逐卡）：防抖合并回源；
    // 终态（final/error）立即回源（终稿卡要马上接替流式卡，不等防抖窗）并刷一次清单，
    // 且等回源落盘卡到手后再摘该会话的 run——流式卡（含中断保留的半截思考）
    // 与落盘卡按 runId+步号无缝交棒，摘早了已流出的内容会在回源飞行途中先闪没。
    if (ev.commandId === sessionIdRef.current && ev.agentKind !== "started" && ev.agentKind !== "usage") {
      if (ev.agentKind === "final" || ev.agentKind === "error") {
        cancelScheduledReload();
        void reloadActiveSession()
          .catch(() => {})
          .finally(() => {
            // 摘的是事件归属会话的 run（ev.commandId=sessionId），不用当前显示会话——
            // 回源飞行途中用户可能已切到别的会话，别误摘那边的活跃 run；
            // 停止受理后用户可能已开新 run，runId 对不上就不摘
            if (!ev.commandId) return;
            const ended = getRun(ev.commandId);
            if (!ended?.runId || !ev.taskId || ended.runId === ev.taskId) endRun(ev.commandId);
          });
        void refreshSessions(sid0).catch(() => {});
      } else {
        scheduleSessionReload();
      }
    }

    // 闹钟唤醒的 run 不经本页发起：显示中会话收到 started 且尚无登记的 run，补登（忙态/停止按钮/流式卡都靠它）。
    if (ev.agentKind === "started" && ev.commandId === sessionIdRef.current && ev.commandId && ev.taskId && !getRun(ev.commandId)) {
      beginRun(ev.commandId, ev.taskId);
    }

    // started/step/final/error：定位所属会话（commandId=sessionId 优先，runId 反查兜底）
    const sid = (ev.commandId && getRun(ev.commandId) ? ev.commandId : null) ?? findSessionByRunId(ev.taskId);
    if (!sid) return;
    const st = getRun(sid);
    if (!st) return;
    if (st.runId && ev.taskId && st.runId !== ev.taskId) return;
    // started 可能先于 HTTP accept 到达：补登 runId，让停止按钮立即可用
    if (!st.runId && ev.taskId) attachRunId(sid, ev.taskId);

    // usage 事件只让前端按 runId 回源最新实测值；摘要压缩不产生此事件。
    if (ev.agentKind === "usage") {
      const rid = st.runId ?? ev.taskId;
      if (rid) refreshRunUsage(sid, rid);
      return;
    }

    // 终态事件（final=done / error=failed，含 cancel 后的 failed）：
    // 界面内容变更由 SSE screens 事件按 screenId 回源，这里不拽用户切界面。
    if (ev.agentKind === "final" || ev.agentKind === "error") {
      // final 回源 run 快照：取最新一轮 LLM usage（上下文/缓存命中/输出）
      const rid = st.runId ?? ev.taskId;
      if (rid) refreshRunUsage(sid, rid);
      // 显示中会话的 run 已由上方终态块等回源后摘（无缝交棒）；非显示会话看不到
      // 流式卡，直接摘即可。
      if (sid !== sessionIdRef.current) endRun(sid);
    }
  });

  const newSession = async () => {
    if (busy) return false;
    const created = await createAgentSession(scope);
    await refreshSessions(scope);
    await openSession(scope, created.sessionId);
    return true;
  };

  const compact = async () => {
    const sid0 = screenIdRef.current;
    const sid = sessionIdRef.current;
    if (!sid || !compactionView.canCompact) return;
    const cm = msg().editors.agent.compaction;
    setCompactionNotice(cm.requesting);
    try {
      const result = await compactAgentSession(sid0, sid);
      if (result.status === "compacted") {
        setCompactionNotice(result.shadowedMessages ? fmt(cm.compacted, { shadowed: result.shadowedMessages }) : cm.compactedPlain);
      } else if (result.status === "queued") {
        setCompactionNotice(result.merged ? cm.queuedMerged : cm.queued);
      } else if (result.status === "running") {
        setCompactionNotice(result.merged ? cm.runningMerged : cm.running);
      } else {
        setCompactionNotice(cm.nothing);
      }
      await reloadActiveSession();
    } catch (e) {
      const message = e instanceof Error ? e.message : String(e);
      const status = typeof e === "object" && e !== null && "status" in e ? Number((e as { status?: unknown }).status) : 0;
      setCompactionNotice(status === 409 ? cm.notAccepted : fmt(cm.failed, { message }));
      await reloadActiveSession().catch(() => {});
    }
  };

  /** 按行删除会话（无需先选中）：删的是当前会话则回落到剩余列表/自动新建。 */
  const deleteSession = async (id: string) => {
    if (runningSessionIds.includes(id)) return false;
    try {
      await deleteAgentSession(scope, id);
      evictSessionMessages(id);
      if (sessionIdRef.current === id) {
        saveLastAgentSessionId(scope, null);
        await ensureSession(scope);
      } else {
        await refreshSessions(scope);
      }
      return true;
    } catch (e) {
      console.error("delete agent session failed", e);
      return false;
    }
  };

  const pickSession = async (id: string) => {
    if (busy || id === sessionId) return false;
    await openSession(scope, id);
    return true;
  };

  const run = async (line: string, opts?: AgentSendOptions) => {
    const raw = line.trim();
    if (!raw) return;
    if (!raw && opts?.skipAppend) return;
    if (syncing) {
      setSendError(msg().app.syncingScreen);
      return;
    }

    setSendError(null);
    let sid = sessionId;
    if (!sid) {
      if (opts?.skipAppend) return;
      try {
        sid = await ensureSession(scope);
      } catch (e) {
        setSendError(e instanceof Error ? e.message : String(e));
        return;
      }
    }

    // 提交即占 busy（runId 待 accept/started 事件补登）；run 态挂在会话上，切界面不丢
    beginRun(sid!);
    try {
      const acc = await agentRunStart(scope, {
        sessionId: sid!,
        message: raw,
        skipAppend: opts?.skipAppend,
        ...(modelValue ? splitModelValue(modelValue) : {}),
        ...(reasoningEffort === "none" ? {} : { reasoningEffort }),
      });
      if (acc.sessionId && acc.sessionId !== sid) {
        endRun(sid!);
        beginRun(acc.sessionId, acc.runId);
        setSessionId(acc.sessionId);
        saveLastAgentSessionId(scope, acc.sessionId);
      } else {
        attachRunId(sid!, acc.runId);
      }
      await reloadActiveSession();
      await refreshSessions(scope);
    } catch (e) {
      endRun(sid!);
      setSendError(e instanceof Error ? e.message : String(e));
      try {
        await postAgentSessionMessage(scope, sid!, {
          role: "assistant",
          // i18n-exempt: 错误正文作为会话记录（持久化数据）写入后端，不随界面语言变
          text: "错误: " + (e instanceof Error ? e.message : String(e)),
        });
        await reloadActiveSession();
      } catch {
        /* 后端 agent 链路未移植时这里也会失败：保持 run 摘除后的空态即可 */
      }
    }
  };

  const send = (line: string, opts?: AgentSendOptions) => run(line, opts);

  const cancelRun = async () => {
    const sid = sessionIdRef.current;
    const sid0 = screenIdRef.current;
    const runId = sid ? getRun(sid)?.runId ?? null : null;
    if (!runId || !sid0 || !sid) return;
    try {
      const r = await agentRunCancel(sid0, runId);
      // 受理成功立即收摊（stopRun）：停止按钮复位、流式卡收起，不等上游——滞留 token
      // 由丢弃标记拦下；后端毫秒级终局事件回源把落盘「已中断」卡（含半截内容）接上。
      // ok=false = 运行未在进行或已结束，这里清掉残留 run 态。
      if (r.ok) stopRun(sid);
      else endRun(sid);
    } catch (e) {
      console.error("cancel agent run failed", e);
    }
  };

  const rerun = async (messageId: string, text: string) => {
    if (busy || !sessionId) return;
    beginRun(sessionId);
    try {
      await truncateAgentSession(scope, sessionId, messageId, "after");
      await reloadActiveSession();
      await run(text, { skipAppend: true });
    } catch (e) {
      endRun(sessionId);
      console.error("rerun message failed", e);
    }
  };

  const truncateForReedit = async (messageId: string) => {
    if (busy || !sessionId) return false;
    await truncateAgentSession(scope, sessionId, messageId, "from");
    await reloadActiveSession();
    // 截断后展示轨条数变了：一次性刷会话清单（列表侧栏的条数/时间）
    void refreshSessions(scope).catch(() => {});
    return true;
  };

  const value: AgentConversation = {
    screenId: scope,
    sessions,
    sessionId,
    messages,
    mainMessages,
    runningSessionIds,
    busy,
    compactionView,
    compactionNotice,
    lastUsage,
    ctxMax,
    textModels,
    modelValue,
    setModelValue,
    reasoningEffort,
    setReasoningEffort,
    declaredEfforts,
    effortChoices,
    newSession,
    pickSession,
    deleteSession,
    compact,
    send,
    cancelRun,
    rerun,
    truncateForReedit,
    sendError,
  };
  return <AgentConversationContext.Provider value={value}>{children}</AgentConversationContext.Provider>;
}
