import { api } from "../api";
import type { LayerDoc } from "./layerDoc";
import { msg } from "../i18n/messages";
import { fmt } from "../i18n/format";

/**
 * 图层文档规则的后端接口（`Core/Media/LayerDocOps` 是唯一实现）。
 *
 * 为什么走后端：这些规则（抠图结果落成智能图层、元素层按 z 插入、文字层 upsert）必须只有一份实现
 * （AGENTS.md §18）。编辑器开着时文档与像素在内存、有撤销栈，**会话状态**留在本地，
 * 但**规则**收归后端——这里只把文档发上去，拿回变换后的文档，照旧 commitStructural。
 * 撤销栈不受影响（一次 commit = 一条 state 快照）。
 */

interface LayerDocResult {
  ok?: boolean;
  docJson?: string;
  layerId?: string;
  smartLayerId?: string;
  error?: string;
}

function parse(result: LayerDocResult, fallbackError: string): { doc: LayerDoc; layerId: string } {
  if (result.error || result.ok === false) throw new Error(result.error || fallbackError);
  if (!result.docJson) throw new Error(fmt(msg().misc.image.noDocReturned, { context: fallbackError }));
  return {
    doc: JSON.parse(result.docJson) as LayerDoc,
    layerId: result.layerId ?? result.smartLayerId ?? "",
  };
}

export interface ApplyRemoveSplitPayload {
  doc: LayerDoc;
  targetLayerId: string;
  repairedUrl?: string;
  cutoutUrl: string;
  sourceUrl?: string;
  srcW: number;
  srcH: number;
  x: number;
  y: number;
  w: number;
  h: number;
  smartParams?: Record<string, unknown>;
  smartName?: string;
}

/** 抠图结果落成智能图层（原图层换修复底图、蒙版保留并停用显影、上方插智能层）。 */
export async function applyRemoveSplitDoc(
  payload: ApplyRemoveSplitPayload
): Promise<{ doc: LayerDoc; smartLayerId: string }> {
  const res = await api<LayerDocResult>("/api/layerdoc/apply-remove-split", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ ...payload, docJson: JSON.stringify(payload.doc), doc: undefined }),
  });
  const parsed = parse(res, msg().misc.image.docTransformFailed);
  return { doc: parsed.doc, smartLayerId: parsed.layerId };
}

export interface UpsertTextLayerPayload {
  doc: LayerDoc;
  /** 按图层 id 更新；不给则新建。 */
  layerId?: string;
  /** 按拆 UI 元素 id 更新（与 layerId 二选一）。 */
  elementId?: string;
  name?: string;
  /** 后端渲染好的文字位图 URL。 */
  url: string;
  srcW: number;
  srcH: number;
  x: number;
  y: number;
  w: number;
  h: number;
  z?: number;
  text?: Record<string, unknown>;
}

/** 建或改文字图层（文字只有后端一处渲染，前端合成把它当位图层画）。 */
export async function upsertTextLayer(
  payload: UpsertTextLayerPayload
): Promise<{ doc: LayerDoc; layerId: string }> {
  const res = await api<LayerDocResult>("/api/layerdoc/upsert-text", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ ...payload, docJson: JSON.stringify(payload.doc), doc: undefined }),
  });
  return parse(res, msg().misc.image.textLayerWriteFailed);
}
