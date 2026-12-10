import { useRef, useState, type PointerEvent as ReactPointerEvent } from "react";

export interface FloatPos {
  x: number;
  y: number;
}

/** 标题栏高度的近似值：拖动夹紧时至少让标题栏留在视口内（面板高度不定，只约束顶边）。 */
const HEAD_HEIGHT = 40;

/** 面板左上角夹在视口内：x ∈ [0, 视口宽 - 面板宽]，y ∈ [0, 视口高 - 标题栏高]。纯函数。 */
export function clampFloatPos(
  pos: FloatPos,
  panelW: number,
  viewportW: number,
  viewportH: number
): FloatPos {
  return {
    x: Math.min(Math.max(pos.x, 0), Math.max(0, viewportW - panelW)),
    y: Math.min(Math.max(pos.y, 0), Math.max(0, viewportH - HEAD_HEIGHT)),
  };
}

/**
 * 浮动面板的标题栏拖动：位置存在 hook 的 state 里（null = 用默认位置，随视口变化重算）。
 * 拖动走 pointer capture；标题栏里的按钮（如关闭）不触发拖动。
 */
export function useFloatPanelDrag(panelW: number, defaultPos: () => FloatPos) {
  const [pos, setPos] = useState<FloatPos | null>(null);
  const dragRef = useRef<{ dx: number; dy: number } | null>(null);
  const current = clampFloatPos(pos ?? defaultPos(), panelW, window.innerWidth, window.innerHeight);

  const onHeadPointerDown = (e: ReactPointerEvent<HTMLElement>) => {
    if (e.button !== 0) return;
    if ((e.target as HTMLElement).closest("button")) return;
    dragRef.current = { dx: e.clientX - current.x, dy: e.clientY - current.y };
    e.currentTarget.setPointerCapture(e.pointerId);
  };

  const onHeadPointerMove = (e: ReactPointerEvent<HTMLElement>) => {
    const drag = dragRef.current;
    if (!drag) return;
    setPos(
      clampFloatPos(
        { x: e.clientX - drag.dx, y: e.clientY - drag.dy },
        panelW,
        window.innerWidth,
        window.innerHeight
      )
    );
  };

  const onHeadPointerUp = (e: ReactPointerEvent<HTMLElement>) => {
    if (!dragRef.current) return;
    dragRef.current = null;
    if (e.currentTarget.hasPointerCapture(e.pointerId)) e.currentTarget.releasePointerCapture(e.pointerId);
  };

  return { pos: current, onHeadPointerDown, onHeadPointerMove, onHeadPointerUp };
}
