import { useCallback, useRef } from "react";
import { LAYER_EDITOR } from "../../config/settings";
import {
  canvasSnapTargets,
  contentBoxOnCanvas,
  layerSnapTargets,
  mergeSnapTargets,
  opaqueBounds,
  snapRectToGuides,
  type Rect,
  type SnapTargets,
} from "../../image/layerPixels";
import { snapRectOriginToGrid, type PixelGrid } from "../../image/pencil";
import { guideTargetsOf, type Guide } from "../../image/guides";
import type { EditorLoop } from "./useEditorLoop";

/** 一次移动手势的吸附上下文（按下时算好，拖动中只读）。 */
interface MoveSnapContext {
  /** 参考线：画布边缘/中线 + 其它可见图层的**内容**边与中线 */
  targets: SnapTargets;
  /** 被拖对象的内容框相对其整框原点的偏移与尺寸（画布单位）；全透明 = null（退回整框） */
  inset: Rect | null;
}

/**
 * 移动手势的吸附（整层移动 / 浮动块移动共用，别各写一份）。
 *
 * 口径：
 * - **空像素不算边**：被拖对象与其它图层都用"alpha > 0 的外接框"参与吸附，
 *   不用带着透明留白的图层框——否则看着没贴上却吸住了（或看着贴上了却没吸）。
 * - 参考线 = 画布边缘/中线 + 其它可见图层的内容边/中线（被拖层自己除外）+ 用户参考线（PS Guides）。
 * - 网格吸附只补**没命中参考线的那个轴**，对齐的也是内容框原点——参考线是用户眼前亮着的目标，
 *   不能被网格后手量化覆盖。
 * - 内容框按下时算一次（拖动中只有被拖层的位置变，像素不变）；按"缓冲对象 + pixelVersion"缓存，
 *   大图不会每次按下都重扫。
 */
export function useMoveSnap(
  loop: EditorLoop,
  zoom: number,
  grid: PixelGrid,
  setGuides: (g: { x: number[]; y: number[] }) => void,
  /** 用户参考线（PS Guides；隐藏时调用方传空表——隐藏的参考线不吸附，PS 同口径）。 */
  userGuides: readonly Guide[] = []
) {
  const ctxRef = useRef<MoveSnapContext | null>(null);
  const cacheRef = useRef(new WeakMap<object, { version: number; bounds: Rect | null }>());

  const boundsOf = useCallback(
    (buf: HTMLCanvasElement): Rect | null => {
      const hit = cacheRef.current.get(buf);
      if (hit && hit.version === loop.pixelVersion) return hit.bounds;
      const ctx = buf.getContext("2d");
      const bounds = ctx && buf.width > 0 && buf.height > 0 ? opaqueBounds(ctx.getImageData(0, 0, buf.width, buf.height)) : null;
      cacheRef.current.set(buf, { version: loop.pixelVersion, bounds });
      return bounds;
    },
    [loop.pixelVersion]
  );

  /** 手势按下：整层移动传 `{ layerId }`，浮动块移动传 `{ float: true }`（要先有浮动块）。 */
  const begin = useCallback(
    (subject: { layerId: string } | { float: true }): void => {
      const doc = loop.docNow();
      let excludeId: string;
      let inset: Rect | null = null;
      if ("layerId" in subject) {
        excludeId = subject.layerId;
        const layer = doc.layers.find((l) => l.id === subject.layerId);
        const buf = loop.buffers.get(subject.layerId);
        const b = layer && buf ? boundsOf(buf) : null;
        if (layer && buf && b) {
          const c = contentBoxOnCanvas(layer, { w: buf.width, h: buf.height }, b);
          inset = { x: c.x - layer.x, y: c.y - layer.y, w: c.w, h: c.h };
        }
      } else {
        const f = loop.floatNow();
        if (!f) {
          ctxRef.current = null;
          return;
        }
        excludeId = f.layerId;
        const b = boundsOf(f.canvas);
        if (b) {
          const c = contentBoxOnCanvas(f.dest, { w: f.canvas.width, h: f.canvas.height }, b);
          inset = { x: c.x - f.dest.x, y: c.y - f.dest.y, w: c.w, h: c.h };
        }
      }
      const others = layerSnapTargets(doc.layers, excludeId, (l) => {
        const buf = loop.buffers.get(l.id);
        const b = buf ? boundsOf(buf) : null;
        // 缓冲未装载或整层全透明：退回整框（没有内容可言，别凭空丢掉参考线）
        return buf && b ? contentBoxOnCanvas(l, { w: buf.width, h: buf.height }, b) : l;
      });
      ctxRef.current = {
        targets: mergeSnapTargets(mergeSnapTargets(canvasSnapTargets(doc.canvas), others), guideTargetsOf(userGuides)),
        inset,
      };
    },
    [loop, boundsOf, userGuides]
  );

  /** 拖动中：`rect` 是被拖对象整框在**未吸附**位置的矩形，返回吸附后的整框（只改 x/y，宽高原样）。 */
  const snap = useCallback(
    (rect: Rect): Rect => {
      const ctx = ctxRef.current;
      if (!ctx) return rect;
      const inset = ctx.inset ?? { x: 0, y: 0, w: rect.w, h: rect.h };
      const content: Rect = { x: rect.x + inset.x, y: rect.y + inset.y, w: inset.w, h: inset.h };
      const tol = LAYER_EDITOR.snapScreenPx / Math.max(0.01, zoom);
      const r = snapRectToGuides(content, ctx.targets, tol);
      setGuides({ x: r.guidesX, y: r.guidesY });
      const gridded = snapRectOriginToGrid(r.rect, grid);
      const cx = r.guidesX.length ? r.rect.x : gridded.x;
      const cy = r.guidesY.length ? r.rect.y : gridded.y;
      return { x: Math.round(cx - inset.x), y: Math.round(cy - inset.y), w: rect.w, h: rect.h };
    },
    [zoom, grid, setGuides]
  );

  return { begin, snap };
}
