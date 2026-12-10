/**
 * 前端偏好持久化（localStorage，写失败静默）：只存用户偏好与缓存游标，不存业务权威态（§3）。
 * ui-split 目前只有 Agent 面板这一组键；后续偏好统一落这里。
 */

const LAYER_EDITOR_AGENT_KEY = "sprite-pipeline.le-agent-visible";
const LAST_AGENT_SESSION_KEY = (screenId: string) => `sprite-pipeline.agent.lastSession.${screenId}`;

/** 图层编辑器右栏缺省视图：**split 工作台优先**（拆层面板+开始拆层开屏即见，2026-11-28 终审
 * 「split 模式默认开启」）；Agent 经常驻 tabs 一键切到。用户切到 Agent 后记住选择（存 "1"）。 */
export function loadLayerEditorAgentVisible(): boolean {
  try {
    return localStorage.getItem(LAYER_EDITOR_AGENT_KEY) === "1";
  } catch {
    return false;
  }
}

export function saveLayerEditorAgentVisible(visible: boolean): void {
  try {
    localStorage.setItem(LAYER_EDITOR_AGENT_KEY, visible ? "1" : "0");
  } catch {
    // 同上：静默忽略
  }
}

/** 上次打开的 Agent 会话（按界面记；对话按界面隔离）。 */
export function loadLastAgentSessionId(screenId: string): string | null {
  try {
    return localStorage.getItem(LAST_AGENT_SESSION_KEY(screenId));
  } catch {
    return null;
  }
}

export function saveLastAgentSessionId(screenId: string, sessionId: string | null): void {
  try {
    if (sessionId) localStorage.setItem(LAST_AGENT_SESSION_KEY(screenId), sessionId);
    else localStorage.removeItem(LAST_AGENT_SESSION_KEY(screenId));
  } catch {
    // 同上
  }
}

/**
 * Agent 推理档：none=关闭（不带 reasoning_effort）；其它值=显式档，按所选模型的
 * capabilities.reasoningEffortOptions 声明渲染（常见 low/medium/high/xhigh，各模型可自定义）。
 */
export type AgentReasoningEffort = "none" | (string & {});

const AGENT_REASONING_KEY = "sprite-pipeline.agent.reasoningEffort";

export function loadAgentReasoningEffort(): AgentReasoningEffort {
  try {
    const raw = localStorage.getItem(AGENT_REASONING_KEY);
    // 任意非空字符串都可能是某模型的声明档位（如 xhigh）；合法性由 Agent 面板按模型档位表归一
    return raw && raw.trim() ? (raw as AgentReasoningEffort) : "none";
  } catch {
    return "none";
  }
}

export function saveAgentReasoningEffort(v: AgentReasoningEffort): void {
  try {
    localStorage.setItem(AGENT_REASONING_KEY, v);
  } catch {
    // 同上
  }
}

/** Agent 编排模型："" = 后端默认；否则 "providerId::modelId"（与 modelOptions.value 同形）。 */
const AGENT_MODEL_KEY = "sprite-pipeline.agent.model";

export function loadAgentModel(): string {
  try {
    return localStorage.getItem(AGENT_MODEL_KEY) ?? "";
  } catch {
    return "";
  }
}

export function saveAgentModel(v: string): void {
  try {
    if (v) localStorage.setItem(AGENT_MODEL_KEY, v);
    else localStorage.removeItem(AGENT_MODEL_KEY);
  } catch {
    // 同上
  }
}
