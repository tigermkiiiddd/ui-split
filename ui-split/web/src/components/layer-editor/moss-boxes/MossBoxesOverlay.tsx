import { useEffect } from "react";
import { LayoutCanvas } from "./LayoutCanvas";
import type { LayoutDoc, LayoutItem } from "../../../image/mossJson";
import type { MossBoxesState } from "./useMossBoxes";

/**
 * MOSS 版面框的画布叠加层：MOSS 文档的像素坐标 = 舞台文档像素（同一张画布），
 * 原点与缩放取自编辑器视图（toScreen / zoom），与拆 UI 框同一套坐标映射。
 * 直接操作（同母产品 LayoutCanvas）：框本身接指针（点选/拖动/手柄缩放/双击写字），
 * 空白处穿透给当前图层工具（CSS 见 app.css `.moss-boxes-overlay`）。
 * 在舞台上按到叠加层之外 = 取消选中框。
 */
export function MossBoxesOverlay({
  doc,
  state,
  toScreen,
  zoom,
}: {
  doc: LayoutDoc;
  state: MossBoxesState;
  toScreen: (x: number, y: number) => { x: number; y: number };
  zoom: number;
}) {
  const origin = toScreen(0, 0);
  const w = Number(doc.width) || 0;
  const h = Number(doc.height) || 0;
  const { selected, setSelected } = state;
  useEffect(() => {
    if (selected < 0) return;
    const onDown = (e: PointerEvent) => {
      const t = e.target as Element | null;
      if (t?.closest(".moss-boxes-overlay") || !t?.closest(".le-stage")) return;
      setSelected(-1);
    };
    // 捕获阶段：舞台的指针处理可能 stopPropagation，取消选中不能依赖冒泡
    window.addEventListener("pointerdown", onDown, true);
    return () => window.removeEventListener("pointerdown", onDown, true);
  }, [selected, setSelected]);
  return (
    <div
      className="moss-boxes-overlay"
      style={{ position: "absolute", left: origin.x, top: origin.y, pointerEvents: "none" }}
    >
      <LayoutCanvas
        doc={doc}
        frameStyle={{ width: w * zoom, height: h * zoom }}
        selected={state.selected}
        onSelect={state.setSelected}
        onAddAt={(rect) => state.addItem("object", rect)}
        onChange={(items: LayoutItem[]) => state.setItems(items)}
        onDelete={state.removeItem}
        onPatchItem={state.typeItem}
        onEditEnd={state.endTyping}
      />
    </div>
  );
}
