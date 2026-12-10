import { api } from "../api";
import { msg } from "../i18n/messages";

export interface EditorInpaintPayload {
  layerId: string;
  layerUrl?: string;
  sourceRef?: string;
  maskUrl?: string;
  maskRef?: string;
  imageBase64?: string;
  sourceBase64?: string;
  maskBase64?: string;
  /** 编辑提示词（必填：局部编辑=按提示词改画蒙版区；纯移除走移除拆图） */
  prompt: string;
  maxSampleEdge?: number;
  colorRestore?: number;
  maskFill?: boolean;
  steps?: number;
  seed?: number;
  /** 界面 id：任务通道的寻址身份（产物按 screen 关联）。 */
  screenId?: string | null;
}

export interface EditorInpaintResponse {
  ok?: boolean;
  error?: string;
  editedVariantId?: string;
  editedUrl?: string;
  width?: number;
  height?: number;
}

/**
 * 调用后端编辑器 AI 局部编辑接口（/api/editor/inpaint，qwen-image-2.1-inpaint 移除/局部重绘工作流）。
 * 同步等待产出编辑后的整图（源图尺寸），变体落库可追溯。
 */
export async function requestEditorInpaint(
  payload: EditorInpaintPayload
): Promise<EditorInpaintResponse> {
  const screenId = payload.screenId;
  const url = screenId
    ? `/api/editor/inpaint?screenId=${encodeURIComponent(screenId)}`
    : "/api/editor/inpaint";

  const bodyData = {
    ...payload,
    sourceBase64: payload.sourceBase64 || payload.imageBase64,
    sourceRef: payload.sourceRef || payload.layerUrl,
    maskRef: payload.maskRef || payload.maskUrl,
    maskBase64: payload.maskBase64,
  };

  const res = await api<EditorInpaintResponse>(url, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(bodyData),
  });
  if (res.error || (res.ok === false)) {
    throw new Error(res.error || msg().misc.image.aiInpaintFailed);
  }
  // 补齐资产 URL 映射（变体 id 转为可直接加载的 /api/gen?id=…）
  if (res.editedVariantId && !res.editedUrl) {
    res.editedUrl = `/api/gen?id=${encodeURIComponent(res.editedVariantId)}`;
  }
  return { ...res, ok: true };
}
