import { useState, useCallback, useMemo } from "react";
import { clientLog } from "../../api";
import { findMaskBoundingBox } from "../../image/removeSplit";
import { requestEditorInpaint } from "../../image/editorInpaint";
import type { useEditorLoop } from "./useEditorLoop";
import { updateLayer, type LayerDoc } from "../../image/layerDoc";
import { fmt, msg } from "../../i18n/messages";

export interface InpaintExecuteParams {
  prompt: string;
  colorRestore?: number;
  maskFill?: boolean;
}

/** AI 局部编辑动作：涂蒙版 → 输提示词 → 编辑器局部重绘 → 编辑结果原地替换图层内容。
 *  与移除拆图共用蒙版画布与校验口径；做完后蒙版保留但停用显影（改动要看得见；同范围可继续改词重跑），
 *  不满意 Ctrl+Z 回退。 */
export function useInpaintAction({
  doc,
  loop,
  screenId,
  loadPixelCanvas,
  setNotice,
}: {
  doc: LayerDoc;
  loop: ReturnType<typeof useEditorLoop>;
  /** 界面 id：任务通道的寻址身份（产物按 screen 关联）。 */
  screenId?: string | null;
  loadPixelCanvas: (url: string) => Promise<HTMLCanvasElement>;
  setNotice: (msg: string | null) => void;
}) {
  const [modalOpen, setModalOpen] = useState(false);
  const [loading, setLoading] = useState(false);
  const [targetLayerId, setTargetLayerId] = useState<string | null>(null);

  const selectedLayer = doc.layers.find((l) => l.id === (targetLayerId ?? doc.selectedId));
  const activeMask = selectedLayer?.hasMask ? loop.masks.get(selectedLayer.id) : null;
  // 范围外接框只给弹窗显示用：弹窗开着才算，并按蒙版像素版本缓存（整幅读蒙版像素很贵，不能每次渲染都算）。
  const maskBbox = useMemo(
    () => (modalOpen && selectedLayer && activeMask ? findMaskBoundingBox(activeMask, selectedLayer) : null),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [modalOpen, activeMask, selectedLayer, loop.pixelVersion]
  );

  /** 打开 AI 局部编辑弹窗 */
  const openModal = useCallback((layerId?: string) => {
    const id = layerId ?? doc.selectedId;
    if (!id) {
      setNotice(msg().layerEditor.maskAction.noSelection);
      return;
    }
    const layer = doc.layers.find((l) => l.id === id);
    if (!layer || !layer.hasMask) {
      setNotice(msg().layerEditor.maskAction.noMask);
      return;
    }
    const mask = loop.masks.get(id);
    if (!mask) {
      setNotice(msg().layerEditor.maskAction.maskNotReady);
      return;
    }
    const bbox = findMaskBoundingBox(mask, layer);
    if (!bbox) {
      setNotice(msg().layerEditor.maskAction.emptyMask);
      return;
    }
    setTargetLayerId(id);
    setModalOpen(true);
  }, [doc, loop.masks, setNotice]);

  const closeModal = useCallback(() => {
    if (!loading) {
      setModalOpen(false);
      setTargetLayerId(null);
    }
  }, [loading]);

  /** 执行 AI 局部编辑请求：结果整图原地替换图层缓冲 */
  const executeInpaint = useCallback(
    async (params: InpaintExecuteParams) => {
      const layerId = targetLayerId ?? doc.selectedId;
      if (!layerId) return;
      const layer = doc.layers.find((l) => l.id === layerId);
      if (!layer || !layer.hasMask) {
        setNotice(msg().layerEditor.maskAction.noMask);
        return;
      }
      const buf = loop.buffers.get(layerId);
      const mask = loop.masks.get(layerId);
      if (!buf || !mask) {
        setNotice(msg().layerEditor.maskAction.pixelsNotReady);
        return;
      }
      const bbox = findMaskBoundingBox(mask, layer);
      if (!bbox) {
        setNotice(msg().layerEditor.maskAction.emptyMask);
        return;
      }

      setLoading(true);
      try {
        const imageBase64 = buf.toDataURL("image/png");
        const maskBase64 = mask.toDataURL("image/png");

        const res = await requestEditorInpaint({
          layerId,
          layerUrl: layer.url,
          maskUrl: layer.maskUrl,
          imageBase64,
          maskBase64,
          prompt: params.prompt,
          colorRestore: params.colorRestore,
          maskFill: params.maskFill,
          screenId: screenId ?? null,
        });

        // 编辑结果为源图尺寸的整图：原地替换图层缓冲。蒙版保留（同范围可继续改词重跑），
        // 但停用显影——涂黑处正是刚改的地方，蒙版还生效的话改动会被自己遮住看不见。
        const editedSrc = res.editedUrl;
        if (!editedSrc) throw new Error(msg().layerEditor.inpaint.noResult);
        const editedCanvas = await loadPixelCanvas(editedSrc);
        const nextBuffers = new Map(loop.buffers);
        nextBuffers.set(layerId, editedCanvas);
        loop.commitStructural({
          doc: updateLayer(loop.docNow(), layerId, { maskDisabled: true }),
          buffers: nextBuffers,
        });
        loop.repaint();

        // 退出蒙版编辑：编辑态的覆盖层同样会盖住改动
        if (loop.maskEditId === layerId) loop.setMaskEditId(null);
        setNotice(msg().layerEditor.inpaint.done);
        setModalOpen(false);
        setTargetLayerId(null);
      } catch (err: unknown) {
        const detail = String((err as { message?: unknown })?.message ?? err);
        setNotice(fmt(msg().layerEditor.inpaint.failed, { detail }));
        clientLog("image.layerEditor", "editor inpaint failed", { error: detail, layerId });
      } finally {
        setLoading(false);
      }
    },
    [targetLayerId, doc, loop, screenId, loadPixelCanvas, setNotice]
  );

  return {
    modalOpen,
    loading,
    targetLayer: selectedLayer,
    maskBbox,
    openModal,
    closeModal,
    executeInpaint,
  };
}
