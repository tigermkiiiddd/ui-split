import type { ProvidersResponse, ProviderModel } from "../types";

/**
 * 任务角色 `role` 实际指向的模型：读后端 GET /api/providers 的 resolvedRoles（同一条解析规则，含拆图通道闸）。
 * 前端不再自己从 capabilities.tasks 挑（多个声明者时挑法会与后端分叉，AGENTS.md §18）。
 * 后端没解析出（缺省 / 0 个 / 多个）或未加载 = null，不兜底。
 */
export function resolvedTaskModel(
  resp: ProvidersResponse | null,
  role: string
): { providerId: string; model: ProviderModel } | null {
  const ref = resp?.resolvedRoles?.[role];
  if (!ref) return null;
  const provider = resp?.providers.find((p) => p.providerId === ref.providerId);
  const model = provider?.models.find((m) => m.id === ref.modelId);
  return provider && model ? { providerId: provider.providerId, model } : null;
}
