import { LAYER_EDITOR } from "../../../config/settings";
import type { TextBox, TextFit } from "../../../image/layerDoc";
import { isAutoTextBox, textBoxFrame, textBoxHandlePoints, type TextBoxHandle } from "./textBoxGeometry";
import { useTextBoxDrag } from "./useTextBoxDrag";

/** 手柄光标（方向语义，与几何无关）。 */
const HANDLE_CURSOR: Record<TextBoxHandle, string> = {
  nw: "nwse-resize",
  se: "nwse-resize",
  ne: "nesw-resize",
  sw: "nesw-resize",
  n: "ns-resize",
  s: "ns-resize",
  e: "ew-resize",
  w: "ew-resize",
};

export interface TextBoxOverlayProps {
  /** 文字层的文本框（null/缺省 = 原点自动框）。 */
  box: TextBox | null | undefined;
  /** 后端渲染回写的超框报告；自动框靠它得到墨迹尺寸。 */
  fit: Pick<TextFit, "inkW" | "inkH"> | null | undefined;
  /** 锁定层：只画框，不给手柄。 */
  locked: boolean;
  toScreen: (x: number, y: number) => { x: number; y: number };
  zoom: number;
  /** 松手写回（属性面板同一写入口）。 */
  commit: (box: TextBox) => Promise<boolean>;
}

/**
 * 文字图层的文本框叠加层（只在选中文字层时由插件登记）。
 * 固定框：虚线；自动框（框即字）：点线，画的是墨迹外接框。框与手柄都是 pointer-events 穿透的，只有手柄可点。
 */
export function TextBoxOverlay({ box, fit, locked, toScreen, zoom, commit }: TextBoxOverlayProps) {
  const { handleSizePx, minSizePx } = LAYER_EDITOR.textBox;
  const base = textBoxFrame(box, fit);
  const drag = useTextBoxDrag({ minSize: minSizePx, commit });
  const frame = drag.preview ?? base;
  if (!frame) return null;

  const p = toScreen(frame.x, frame.y);
  const q = toScreen(frame.x + frame.w, frame.y + frame.h);
  const auto = !drag.preview && isAutoTextBox(box);
  const half = handleSizePx / 2;

  return (
    <>
      <div
        className={auto ? "text-box-frame text-box-frame--auto" : "text-box-frame"}
        style={{ left: p.x, top: p.y, width: Math.max(1, q.x - p.x), height: Math.max(1, q.y - p.y) }}
      />
      {!locked &&
        textBoxHandlePoints(frame).map((pt) => {
          const s = toScreen(pt.x, pt.y);
          return (
            <div
              key={pt.id}
              className="text-box-handle"
              data-handle={pt.id}
              style={{
                left: s.x - half,
                top: s.y - half,
                width: handleSizePx,
                height: handleSizePx,
                cursor: HANDLE_CURSOR[pt.id],
              }}
              onPointerDown={(e) => drag.begin(pt.id, frame, zoom, e)}
              onPointerMove={drag.move}
              onPointerUp={drag.end}
              onPointerCancel={drag.cancel}
            />
          );
        })}
    </>
  );
}
