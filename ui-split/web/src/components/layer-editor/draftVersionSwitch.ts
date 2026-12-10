import type { LayerDraftScope } from "../../image/layerDraft";

/**
 * 已装载草稿时，界面 screens 事件带来的当前版本身份（screen.currentVersionId）与编辑器正在用的草稿键不同 →
 * 返回要切过去的新草稿键；相同或取不到版本身份则返回 null（不重载）。
 */
export function switchedDraftScope(loaded: LayerDraftScope | undefined, currentVersionId: string | null | undefined): LayerDraftScope | null {
  if (!loaded || !currentVersionId || currentVersionId === loaded.versionKey) return null;
  return { screenId: loaded.screenId, versionKey: currentVersionId };
}
