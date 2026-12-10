import type { ProviderModel, ProviderView } from "../types";

/** 编排模型一体选择器的一项：value = `providerId::modelId`。 */
export interface ModelOption {
  provider: ProviderView;
  model: ProviderModel;
  value: string;
}

/** 在 provider 清单里按模型类型展开可选模型（数据源 = GET /api/providers，前端不写死）。 */
export function modelOptionsOf(
  providers: ProviderView[],
  type: ProviderModel["type"]
): ModelOption[] {
  return providers.flatMap((p) =>
    p.models
      .filter((m) => m.type === type)
      .map((m) => ({ provider: p, model: m, value: `${p.providerId}::${m.id}` }))
  );
}

/** 从一体选择器的值拆出 providerId/modelId。 */
export function splitModelValue(value: string): { providerId: string; modelId: string } {
  const sep = value.indexOf("::");
  return { providerId: value.slice(0, sep), modelId: value.slice(sep + 2) };
}
