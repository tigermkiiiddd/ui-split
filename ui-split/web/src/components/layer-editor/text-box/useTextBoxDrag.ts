import { useCallback, useRef, useState, type PointerEvent as ReactPointerEvent } from "react";
import type { CropRect } from "../../../image/crop";
import type { TextBox } from "../../../image/layerDoc";
import { resizeTextBoxFrame, sameFrame, textBoxFromFrame, type TextBoxHandle } from "./textBoxGeometry";

interface DragState {
  handle: TextBoxHandle;
  startX: number;
  startY: number;
  zoom: number;
  base: CropRect;
  /** 拖动中最新的框（画布像素）；没动过 = null。 */
  last: CropRect | null;
}

/**
 * 文本框手柄拖动（逻辑层）：拖动途中只在本地预览虚线框，松手才经 `commit`（即属性面板同一写入口 patchText）
 * 交给后端重渲染；commit 失败或没动过则预览撤回到原框。
 */
export function useTextBoxDrag(keys: {
  /** 手柄边长下限（画布像素）。 */
  minSize: number;
  /** 松手写回：返回是否真的写入。 */
  commit: (box: TextBox) => Promise<boolean>;
}) {
  const { minSize, commit } = keys;
  /** 拖动预览框（画布像素）；null = 显示已提交的框。 */
  const [preview, setPreview] = useState<CropRect | null>(null);
  const drag = useRef<DragState | null>(null);

  const begin = useCallback(
    (handle: TextBoxHandle, base: CropRect, zoom: number, e: ReactPointerEvent<HTMLElement>) => {
      if (e.button !== 0) return;
      // 手柄命中优先于层拖动：不冒泡到舞台，免得同时开始移动整层
      e.stopPropagation();
      e.currentTarget.setPointerCapture(e.pointerId);
      drag.current = { handle, startX: e.clientX, startY: e.clientY, zoom: zoom > 0 ? zoom : 1, base, last: null };
    },
    []
  );

  const move = useCallback(
    (e: ReactPointerEvent<HTMLElement>) => {
      const d = drag.current;
      if (!d) return;
      e.stopPropagation();
      const next = resizeTextBoxFrame(d.base, d.handle, (e.clientX - d.startX) / d.zoom, (e.clientY - d.startY) / d.zoom, minSize);
      d.last = next;
      setPreview(next);
    },
    [minSize]
  );

  const end = useCallback(
    (e: ReactPointerEvent<HTMLElement>, cancelled: boolean) => {
      const d = drag.current;
      drag.current = null;
      if (!d) return;
      e.stopPropagation();
      if (e.currentTarget.hasPointerCapture(e.pointerId)) e.currentTarget.releasePointerCapture(e.pointerId);
      const final = cancelled ? null : d.last;
      if (!final || sameFrame(final, d.base)) {
        setPreview(null);
        return;
      }
      // 预览保持到写回完成：后端重渲染前不闪回旧框；写回失败（commit 返回 false）则撤回
      setPreview(final);
      void commit(textBoxFromFrame(final)).finally(() => setPreview(null));
    },
    [commit]
  );

  return {
    preview,
    begin,
    move,
    end: (e: ReactPointerEvent<HTMLElement>) => end(e, false),
    cancel: (e: ReactPointerEvent<HTMLElement>) => end(e, true),
  };
}
