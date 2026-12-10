import { useCallback, useState } from "react";
import { clientLog } from "../../api";
import { fmt, msg } from "../../i18n/messages";
import { composeDocCanvas } from "../../image/layerCompose";
import type { ResampleMode } from "../../image/resample";
import { requestEditorOutpaint } from "../../image/editorOutpaint";
import type { useEditorLoop } from "./useEditorLoop";

/**
 * 图层编辑器的「AI 扩图」（编辑器外补画板工作流）。
 *
 * 与「画布大小」（几何扩容：画布变大、新区域透明）是两件不同的事：
 * - **画布大小** = 纯几何改边界，一步就能做，不需要 AI。
 * - **AI 扩图** = 把画布里的透明区域真的补上内容。典型用法是先用「画布大小」把画布拉宽，
 *   再 AI 扩图补满——两步分开，因为「扩多少」是几何决定、「补什么」才是创作决定。
 *
 * 扩图量不需要用户填：后端从合成图的透明边距自己量，向上取整到 16 喂模型、出图裁回原尺寸。
 * 这里负责把文档合成成当前画布图递过去，把结果作为新一步落进草稿（可撤销）。
 *
 * **合成口径**：用 `composeDocCanvas` 走导出同一条实现——扩图看到的就是用户看到的画面，
 * 不多不少（不能用预览缩略图口径，那会把尺寸和像素都改掉）。
 */
export function useAiOutpaintAction({
  loop,
  screenId,
  resample,
  loadPixelCanvas,
  setNotice,
}: {
  loop: ReturnType<typeof useEditorLoop>;
  /** 界面 id：任务通道的寻址身份（产物按 screen 关联）。 */
  screenId?: string | null;
  /** 收浮动块时的重采样模式（与导出/图像大小同一设置，避免两处口径不同）。 */
  resample: ResampleMode;
  loadPixelCanvas: (url: string) => Promise<HTMLCanvasElement>;
  setNotice: (msg: string | null) => void;
}) {
  const [open, setOpen] = useState(false);
  const [loading, setLoading] = useState(false);

  const openModal = useCallback(() => setOpen(true), []);
  const closeModal = useCallback(() => {
    if (!loading) setOpen(false);
  }, [loading]);

  /** 执行 AI 扩图：整张画布合成图送后端 → 补全结果作为新一步落进草稿。 */
  const execute = useCallback(
    async (params: { prompt: string }) => {
      setLoading(true);
      try {
        // 先收掉浮动块，保证合成结果与用户当前看到的一致（与导出/保存同口径）。
        if (loop.float) loop.commitFloat(resample);
        const doc = loop.docNow();
        const composed = composeDocCanvas(doc, loop.buffers, loop.masks);
        const imageBase64 = composed.toDataURL("image/png");

        const res = await requestEditorOutpaint({
          sourceBase64: imageBase64,
          prompt: params.prompt,
          screenId: screenId ?? null,
        });
        const url = res.url;
        if (!url) throw new Error(msg().layerEditor.outpaint.noResult);

        const resultCanvas = await loadPixelCanvas(url);
        const w = res.width ?? resultCanvas.width;
        const h = res.height ?? resultCanvas.height;
        if (w !== doc.canvas.w || h !== doc.canvas.h) {
          throw new Error(fmt(msg().layerEditor.outpaint.sizeMismatch, { w, h, cw: doc.canvas.w, ch: doc.canvas.h }));
        }
        // 结果 = 整张画布补全后的图，语义上是「底图变完整了」。
        // 所以替换**最底层**图层的像素缓冲，上方图层（文字、贴图、智能层）原样保留。
        // 不新开一层：新层会把原来的底图压住，用户再编辑时看到的是两张图叠着。
        const bottom = doc.layers[0];
        if (!bottom) throw new Error(msg().layerEditor.outpaint.noLayers);
        const nextBuffers = new Map(loop.buffers);
        nextBuffers.set(bottom.id, resultCanvas);
        loop.commitStructural({ doc, buffers: nextBuffers });
        loop.repaint();
        setNotice(msg().layerEditor.outpaint.done);
        setOpen(false);
      } catch (err: unknown) {
        const detail = String((err as { message?: unknown })?.message ?? err);
        setNotice(fmt(msg().layerEditor.outpaint.failed, { detail }));
        clientLog("image.layerEditor", "editor outpaint failed", { error: detail });
      } finally {
        setLoading(false);
      }
    },
    [loop, screenId, resample, loadPixelCanvas, setNotice]
  );

  return { open, openModal, closeModal, execute, loading };
}
