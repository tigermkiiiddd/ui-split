import { useCallback, useEffect, useRef, useState } from "react";
import type { PointerEvent as ReactPointerEvent } from "react";
import type { CropHandle, CropRect } from "../../../image/crop";
import { moveBoxRect, resizeBoxRect, sameBoxRect, type BoundsSize } from "./boxRect";

/** 屏幕位移超过它（像素）才算拖动；以内仍是点击选中。 */
const DRAG_THRESHOLD_PX = 4;

interface Gesture {
  id: string;
  /** 按下时的屏幕坐标 */
  sx: number;
  sy: number;
  /** 按下时的元素框（原图像素） */
  base: CropRect;
  /** "move" = 平移；其余 = 拖哪个手柄缩放 */
  handle: CropHandle;
  zoom: number;
  moved: boolean;
}

export interface BoxRectPos extends CropRect {
  id: string;
}

/**
 * 拆 UI 元素框拖动（平移 / 手柄缩放）。手势只产出「新矩形」，落库交给调用方 `commit`（后端唯一规则）：
 * - 拖动中：`preview` 给出该框的实时矩形（原图像素，已夹在原图内）；
 * - 松手：超过阈值 → `commit(id, rect)`；没超过 → 当点击（`onClick`）；
 * - 松手到后端回源之间 `settled` 保持新矩形，免得框先弹回旧处再跳过去；提交失败 / 回源后清掉。
 * pointercancel 还原。
 */
export function useBoxDrag(opts: {
  /** 原图像素尺寸：位置与大小都夹在其中。 */
  bounds: BoundsSize;
  /** 缩放后的最小边长（原图像素）。 */
  minSize: number;
  /** 松手提交；`before` = 手势开始前的矩形（撤销用）。 */
  commit: (id: string, rect: CropRect, before: CropRect) => Promise<void>;
  onClick: (id: string) => void;
}) {
  const { bounds, minSize, commit, onClick } = opts;
  const gesture = useRef<Gesture | null>(null);
  const [preview, setPreview] = useState<BoxRectPos | null>(null);
  const [settled, setSettled] = useState<BoxRectPos | null>(null);

  const begin = useCallback(
    (
      e: ReactPointerEvent<HTMLElement>,
      // 调用方给「屏幕上此刻的矩形」（含刚松手、尚待回源的缩放结果），不是 props 里可能滞后的 bbox
      el: { id: string; bbox: CropRect },
      zoom: number,
      handle: CropHandle
    ) => {
      if (e.button !== 0) return;
      e.stopPropagation(); // 不让画布工具（平移/框选）把这次按下当成自己的手势
      e.currentTarget.setPointerCapture(e.pointerId);
      gesture.current = {
        id: el.id,
        sx: e.clientX,
        sy: e.clientY,
        base: el.bbox,
        handle,
        zoom: Math.max(0.01, zoom),
        moved: false,
      };
    },
    []
  );

  const rectOf = useCallback(
    (g: Gesture, e: ReactPointerEvent<HTMLElement>): BoxRectPos => {
      const dx = (e.clientX - g.sx) / g.zoom;
      const dy = (e.clientY - g.sy) / g.zoom;
      const r =
        g.handle === "move"
          ? moveBoxRect(g.base, dx, dy, bounds)
          : resizeBoxRect(g.base, g.handle, dx, dy, bounds, minSize);
      return { id: g.id, ...r };
    },
    [bounds, minSize]
  );

  const move = useCallback(
    (e: ReactPointerEvent<HTMLElement>) => {
      const g = gesture.current;
      if (!g) return;
      if (!g.moved && Math.hypot(e.clientX - g.sx, e.clientY - g.sy) < DRAG_THRESHOLD_PX) return;
      g.moved = true;
      setPreview(rectOf(g, e));
    },
    [rectOf]
  );

  const end = useCallback(
    (e: ReactPointerEvent<HTMLElement>) => {
      const g = gesture.current;
      gesture.current = null;
      if (!g) return;
      setPreview(null);
      if (!g.moved) {
        onClick(g.id);
        return;
      }
      const next = rectOf(g, e);
      if (sameBoxRect(next, g.base)) return;
      setSettled(next);
      commit(next.id, next, g.base).catch((err) => {
        console.error("ui-split moveBox failed", err);
        setSettled(null);
      });
    },
    [commit, onClick, rectOf]
  );

  const cancel = useCallback(() => {
    gesture.current = null;
    setPreview(null);
  }, []);

  /** 回源后元素的真实矩形追上了 settled → 不再需要它。 */
  const syncWith = useCallback((id: string, rect: CropRect) => {
    setSettled((s) => (s && s.id === id && sameBoxRect(s, rect) ? null : s));
  }, []);

  // 卸载时不遗留手势
  useEffect(() => () => void (gesture.current = null), []);

  return { preview, settled, begin, move, end, cancel, syncWith };
}
