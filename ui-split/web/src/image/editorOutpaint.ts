import { api } from "../api";
import { msg } from "../i18n/messages";

export interface OutpaintPads {
  left: number;
  right: number;
  top: number;
  bottom: number;
}

export interface EditorOutpaintPayload {
  /** 扩图源图：variantId / 本机路径 / base64 三选一（与 AI 局部编辑同口径，直传图层 URL 亦可）。 */
  sourceRef?: string;
  sourceBase64?: string;
  /** 扩图描述（必填）：外扩区要延续什么。空描述会让模型把新区填成纯色底。 */
  prompt: string;
  maxSampleEdge?: number;
  colorRestore?: number;
  steps?: number;
  seed?: number;
  /** 界面 id：任务通道的寻址身份（产物按 screen 关联）。 */
  screenId?: string | null;
}

export interface EditorOutpaintResponse {
  ok?: boolean;
  error?: string;
  taskId?: string;
  variantId?: string;
  url?: string;
  width?: number;
  height?: number;
  /** 前端展示用：图的透明边距（真实画布尺寸对应的四边）。 */
  pads?: OutpaintPads;
  /** 实际喂给模型的四边（向上取整到 16 后的值，仅供排查）。 */
  generatedPads?: OutpaintPads;
}

/**
 * 调用后端编辑器 AI 扩图接口（/api/editor/outpaint，编辑器外补画板工作流）。
 *
 * **不需要传扩图量**：后端从源图的透明边距自己量（用户把画布拉大多少就补多少），
 * 生成时向上取整到 16 的倍数、出图后把多补的零头裁掉——成品尺寸恒等于源图画布。
 * 同步等待产出补全后的整图。
 */
export async function requestEditorOutpaint(
  payload: EditorOutpaintPayload
): Promise<EditorOutpaintResponse> {
  const screenId = payload.screenId;
  const url = screenId
    ? `/api/editor/outpaint?screenId=${encodeURIComponent(screenId)}`
    : "/api/editor/outpaint";

  const bodyData = {
    ...payload,
    sourceBase64: payload.sourceBase64,
    sourceRef: payload.sourceRef,
  };

  const res = await api<EditorOutpaintResponse>(url, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(bodyData),
  });
  if (res.error || res.ok === false) {
    throw new Error(res.error || msg().misc.image.aiOutpaintFailed);
  }
  if (res.variantId && !res.url) {
    res.url = `/api/gen?id=${encodeURIComponent(res.variantId)}`;
  }
  return { ...res, ok: true };
}
