import { useState, useCallback, useMemo, useEffect } from "react";
import { clientLog, fetchProviders, peekProvidersCache } from "../../api";
import { resolvedTaskModel } from "../../graph/modelTasks";
import { applyRemoveSplitDoc as applyRemoveSplitDocApi } from "../../image/layerDocApi";
import type { LayerDoc } from "../../image/layerDoc";
import {
  expandCropBox,
  findMaskBoundingBox,
  findMaskPixelBox,
  pixelBoxToDoc,
  requestRemoveSplit,
} from "../../image/removeSplit";
import { fmt, msg } from "../../i18n/messages";
import type { ModelCapabilities } from "../../types";
import type { useEditorLoop } from "./useEditorLoop";

export interface RemoveSplitExecuteParams {
  prompt?: string;
  cutoutPrompt?: string;
  maxSampleEdge?: number;
  colorRestore?: number;
  cutoutColorRestore?: number;
  maskFill?: boolean;
  /** 背景修复链蒙版外扩倍数（能力不支持时由 hook 丢弃）。 */
  removeCropExpand?: number;
  /** 抠图链蒙版外扩倍数（能力不支持时由 hook 丢弃）。 */
  cutoutCropExpand?: number;
}

/** 蒙版外扩预览的一个框（画布坐标）。 */
export interface CropPreviewItem {
  rect: { x: number; y: number; w: number; h: number };
  color: string;
  label: string;
}

/** 外扩预览两框（画布坐标）→ 舞台虚线框项：颜色与标签单源，弹窗与拆层表单共用。 */
export function cropPreviewItems(
  removeRect: CropPreviewItem["rect"],
  cutoutRect: CropPreviewItem["rect"]
): CropPreviewItem[] {
  const t = msg().layerEditor.removeSplit;
  return [
    { rect: removeRect, color: "#9ec9ff", label: t.removeExpandLabel },
    { rect: cutoutRect, color: "#ffc266", label: t.cutoutExpandLabel },
  ];
}

export function useRemoveSplitAction({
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
  // 范围外接框只给弹窗显示用：**弹窗开着才算**，并按蒙版像素版本缓存。
  // 它要整幅读一遍蒙版像素（2K 图 = 一千多万字节），曾经每次渲染都算——带蒙版的层上每拖一下画笔就卡一下。
  const maskBbox = useMemo(
    () => (modalOpen && selectedLayer && activeMask ? findMaskBoundingBox(activeMask, selectedLayer) : null),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [modalOpen, activeMask, selectedLayer, loop.pixelVersion]
  );

  // 「蒙版外扩」能力：remove_split 在当前通道下后端解析到的那个模型（未解析 = null，不兜底）
  const [cropCaps, setCropCaps] = useState<ModelCapabilities | null>(
    () => resolvedTaskModel(peekProvidersCache(), "remove_split")?.model.capabilities ?? null
  );
  useEffect(() => {
    let alive = true;
    fetchProviders()
      .then((r) => {
        if (alive) setCropCaps(resolvedTaskModel(r, "remove_split")?.model.capabilities ?? null);
      })
      .catch((err: unknown) => {
        clientLog("image.layerEditor", "providers load failed", { error: String(err) });
      });
    return () => {
      alive = false;
    };
  }, []);
  const cropExpandRange = cropCaps?.cropExpandRange ?? null;
  const [removeExpand, setRemoveExpand] = useState(1.0);
  const [cutoutExpand, setCutoutExpand] = useState(1.0);
  // 弹窗打开（或能力刚加载到）时用模板默认值初始化（后端声明的 cropExpandDefault，两链同值）；缺失回落到区间下限
  useEffect(() => {
    const range = cropCaps?.cropExpandRange;
    if (!modalOpen || !range) return;
    const def = cropCaps?.cropExpandDefault ?? range.min;
    setRemoveExpand(def);
    setCutoutExpand(def);
  }, [modalOpen, cropCaps]);

  // 蒙版外接框（裁剪预览用）：**透明 = 涂过 = 要改**（编辑器新建蒙版全白，黑笔 destination-out 削 alpha）。
  // 扫像素很贵，只随蒙版版本变化重算；外扩倍数拖动时只走下面的廉价换算，不重扫。
  const maskPixelBox = useMemo(
    () =>
      modalOpen && activeMask && cropExpandRange
        ? findMaskPixelBox(activeMask, (_r, alpha) => alpha < 128)
        : null,
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [modalOpen, activeMask, cropExpandRange, loop.pixelVersion]
  );
  const cropPreviewBoxes = useMemo(() => {
    if (!maskPixelBox || !activeMask || !selectedLayer) return null;
    const mw = activeMask.width;
    const mh = activeMask.height;
    const removeBox = expandCropBox(maskPixelBox, mw, mh, removeExpand);
    const cutoutBox = expandCropBox(maskPixelBox, mw, mh, cutoutExpand);
    const preview = cropPreviewItems(
      pixelBoxToDoc(removeBox, mw, mh, selectedLayer),
      pixelBoxToDoc(cutoutBox, mw, mh, selectedLayer)
    );
    return {
      preview,
      // 裁剪框尺寸 = 蒙版像素系（后端按蒙版/图像像素裁剪）
      removeSize: { w: removeBox.w, h: removeBox.h },
      cutoutSize: { w: cutoutBox.w, h: cutoutBox.h },
    };
  }, [maskPixelBox, activeMask, selectedLayer, removeExpand, cutoutExpand]);

  /** 打开 AI 移除与拆图弹窗 */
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

  /** 执行 AI 移除与拆图请求 */
  const executeRemoveSplit = useCallback(
    async (params: RemoveSplitExecuteParams) => {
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

        const res = await requestRemoveSplit({
          layerId,
          layerUrl: layer.url,
          maskUrl: layer.maskUrl,
          imageBase64,
          maskBase64,
          prompt: params.prompt,
          cutoutPrompt: params.cutoutPrompt,
          maxSampleEdge: params.maxSampleEdge,
          colorRestore: params.colorRestore,
          cutoutColorRestore: params.cutoutColorRestore,
          maskFill: params.maskFill,
          // 能力不支持外扩（cropExpandRange 为 null）时整个不传，后端按模板默认走
          removeCropExpand: cropExpandRange ? params.removeCropExpand : undefined,
          cutoutCropExpand: cropExpandRange ? params.cutoutCropExpand : undefined,
          bbox,
          screenId: screenId ?? null,
        });

        // 加载修复背景与抠图缓冲
        const repairedSrc = res.repairedUrl || res.repairedBase64;
        const repairedCanvas = repairedSrc ? await loadPixelCanvas(repairedSrc) : null;

        const cutoutSrc = res.sourceUrl || res.cutoutUrl || res.cutoutBase64;
        let cutoutCanvas: HTMLCanvasElement | null = null;
        if (cutoutSrc) {
          cutoutCanvas = await loadPixelCanvas(cutoutSrc);
        }

        const smartSrcW = res.cutoutWidth ?? res.srcW ?? cutoutCanvas?.width ?? 2048;
        const smartSrcH = res.cutoutHeight ?? res.srcH ?? cutoutCanvas?.height ?? 2048;

        const layerX = layer.x ?? 0;
        const layerY = layer.y ?? 0;
        const targetX = res.bbox ? layerX + res.bbox.x : bbox.x;
        const targetY = res.bbox ? layerY + res.bbox.y : bbox.y;
        const targetW = res.bbox ? res.bbox.w : bbox.w;
        const targetH = res.bbox ? res.bbox.h : bbox.h;

        // 文档变换走后端（LayerDocOps 是这条规则的唯一实现，§18）；前端只把结果装进撤销栈。
        const { doc: nextDoc, smartLayerId } = await applyRemoveSplitDocApi({
          doc: loop.docNow(),
          targetLayerId: layerId,
          repairedUrl: res.repairedUrl,
          cutoutUrl: res.cutoutUrl ?? res.cutoutBase64 ?? "",
          sourceUrl: res.sourceUrl ?? res.cutoutUrl ?? res.cutoutBase64 ?? "",
          srcW: smartSrcW,
          srcH: smartSrcH,
          x: targetX,
          y: targetY,
          w: targetW,
          h: targetH,
          smartParams: res.smartParams,
        });
        const nextBuffers = new Map(loop.buffers);
        if (repairedCanvas) nextBuffers.set(layerId, repairedCanvas);
        if (cutoutCanvas && smartLayerId) nextBuffers.set(smartLayerId, cutoutCanvas);
        // 蒙版不冲掉：applyRemoveSplitDoc 已把它停用显影（改完的地方要让人看到），缓冲与数据原样保留
        loop.commitStructural({ doc: nextDoc, buffers: nextBuffers });
        loop.repaint();

        // 退出蒙版编辑：编辑态的覆盖层同样会盖住改动
        if (loop.maskEditId === layerId) loop.setMaskEditId(null);
        setNotice(msg().layerEditor.removeSplit.done);
        setModalOpen(false);
        setTargetLayerId(null);
      } catch (err: unknown) {
        const detail = String((err as { message?: unknown })?.message ?? err);
        setNotice(fmt(msg().layerEditor.removeSplit.failed, { detail }));
        clientLog("image.layerEditor", "remove-split failed", { error: detail, layerId });
      } finally {
        setLoading(false);
      }
    },
    [targetLayerId, doc, loop, screenId, loadPixelCanvas, setNotice, cropExpandRange]
  );

  return {
    modalOpen,
    loading,
    targetLayer: selectedLayer,
    maskBbox,
    openModal,
    closeModal,
    executeRemoveSplit,
    /** 蒙版外扩区间（null = 后端不支持，面板不显示外扩设置） */
    cropExpandRange,
    removeExpand,
    setRemoveExpand,
    cutoutExpand,
    setCutoutExpand,
    /** 外扩预览框（仅弹窗开着且能力支持时非 null），给舞台画虚线框 */
    cropPreview: cropPreviewBoxes?.preview ?? null,
    removeCropSize: cropPreviewBoxes?.removeSize ?? null,
    cutoutCropSize: cropPreviewBoxes?.cutoutSize ?? null,
  };
}
